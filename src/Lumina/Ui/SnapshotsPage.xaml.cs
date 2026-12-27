using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Lumina.Library;
using Lumina.Settings;
using Lumina.Snapshots;
using Lumina.Ui;

namespace Lumina;

/// <summary>
/// The Snapshots section: every saved moment in justified cinematic rows, searchable by title and dialogue,
/// with a large view whose main action goes back to the scene. Capture and playback stay in MainWindow;
/// this page owns the gallery itself and asks through events.
/// </summary>
public partial class SnapshotsPage : UserControl
{
    public event Action<Db.Snapshot>? PlayRequested;
    public event Action<string>? Notify;
    /// <summary>A moment was deleted, favorited or relinked: the Home row must not go stale.</summary>
    public event Action? Changed;

    public bool IsLightboxOpen => Lightbox.Visibility == Visibility.Visible;
    public bool IsMenuOpen => LbMenu.IsOpen;

    /// <summary>True for a moment that must stay hidden (its source is in a locked folder).</summary>
    public Func<Db.Snapshot, bool>? IsHidden { get; set; }

    /// <summary>True for a library path inside a locked folder: never attached by matching.</summary>
    public Func<string, bool>? IsLockedPath { get; set; }

    const int BatchSize = 120;
    const double TargetRowHeight = 190;
    const double Gap = 10;

    List<Db.Snapshot> _all = new();          // recorded moments whose picture is on disk
    List<Db.Snapshot> _flat = new();         // what is shown, in display order (the lightbox walks this)
    readonly Dictionary<long, Border> _tiles = new();
    int _shownCount = BatchSize;
    int _reloadSeq;
    bool _quietSearch;
    bool _folderMissing;
    double _renderedWidth;
    Db.Snapshot? _lightboxMoment;
    SnapshotLightboxLogic.Zoom _zoom = SnapshotLightboxLogic.Zoom.Fit;
    double _fitW, _fitH;
    bool _dragging;
    Point _dragStart;
    SnapshotLightboxLogic.Zoom _dragZoom;
    int _lightboxSeq;
    long? _pendingMomentId;
    int _pendingSeq;
    double? _loadedAspect;
    long _loadedAspectFor = -1;
    readonly System.Windows.Threading.DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };

    public SnapshotsPage()
    {
        InitializeComponent();
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); if (Math.Abs(GroupsHost.ActualWidth - _renderedWidth) > 40) Render(); };
        SizeChanged += (_, _) => { _resizeTimer.Stop(); _resizeTimer.Start(); };
        Scroller.ScrollChanged += (_, e) =>
        {
            if (_shownCount < _flat.Count && e.VerticalOffset > Scroller.ScrollableHeight - 700)
            {
                _shownCount += BatchSize;
                Render(keepScroll: true);
            }
        };
        bool byTitle = SnapshotGalleryLogic.GroupingDefault(AppSettings.Get("snapshots.grouping")) == "by-title";
        GroupByTitle.IsChecked = byTitle;
        GroupAll.IsChecked = !byTitle;
        PreviewKeyDown += OnPageKey;
        Stage.SizeChanged += (_, _) => { LayoutPhoto(); ApplyZoom(); };
    }

    // ---------- loading ----------

    /// <summary>Opens the gallery, optionally filtered to one title (the details page shelf and the player menu land here).</summary>
    public void Open(string? titleFilter = null)
    {
        _pendingMomentId = null;
        if (titleFilter != null)
        {
            _quietSearch = true;
            SearchBox.Text = titleFilter;
            _quietSearch = false;
            SearchHint.Visibility = Visibility.Collapsed;
        }
        _shownCount = BatchSize;
        _ = ReloadAsync();
    }

    public void Refresh()
    {
        _pendingMomentId = null;
        _ = ReloadAsync();
    }

    /// <summary>Opens the gallery straight into one moment's large view (the Home snapshots row lands here).
    /// Filters are cleared first, or a leftover search could hide the very moment asked for.</summary>
    public void OpenMoment(long momentId)
    {
        _quietSearch = true;
        SearchBox.Text = "";
        _quietSearch = false;
        SearchHint.Visibility = Visibility.Visible;
        ChipAll.IsChecked = true;
        // Grouping keeps the user's remembered choice; opening one moment must not flatten the gallery.
        _shownCount = BatchSize;
        _ = ReloadAsync(momentId);
    }

    async Task ReloadAsync(long? pendingMomentId = null)
    {
        var seq = ++_reloadSeq;
        _pendingMomentId = pendingMomentId;
        _pendingSeq = seq;
        try
        {
            var folder = SnapshotCaptureSettings.FromSettings().Folder;
            var (visible, folderMissing) = await Task.Run(() =>
            {
                bool missing = !Directory.Exists(folder);
                // Recursive: flat snapshots and per-title subfolders both belong in the gallery.
                var folderImages = missing
                    ? new List<(string, long)>()
                    : SnapshotGalleryLogic.ScanFolderImages(folder);
                var (imports, vis, upgrades) = SnapshotGalleryLogic.Reconcile(Db.Snapshots(), folderImages);
                foreach (var (path, created) in imports)
                {
                    var size = SnapshotImageInfo.SizeOf(path);
                    // A name this app wrote still knows its moment (title, episode, scene time),
                    // even when the record lives in another copy of the database. The source
                    // file is not in the name, so there is still no Play from here. Insert-only:
                    // a capture that recorded the same path first keeps its real facts.
                    SnapshotNaming.TryParseName(path, out var parsed);
                    Db.AddImportedSnapshot(path, parsed?.Title,
                        parsed?.Season != null || parsed?.Episode != null ? "show" : parsed != null ? "movie" : null,
                        parsed?.Year, parsed?.Season, parsed?.Episode, parsed?.PositionSec,
                        created, size?.Width, size?.Height);
                }
                foreach (var (id, parsed) in upgrades)
                    Db.UpgradeImportedSnapshot(id, parsed.Title,
                        parsed.Season != null || parsed.Episode != null ? "show" : "movie",
                        parsed.Year, parsed.Season, parsed.Episode, parsed.PositionSec);
                // A moment that knows its title, episode and scene but not its file gets the
                // file back when exactly one library item matches. Ambiguous or locked matches
                // attach nothing. This runs on every load, so a title added to the library
                // later completes its moments by itself.
                var attachments = SnapshotGalleryLogic.LibraryAttachments(
                    Db.Snapshots(), Db.List(), m => IsLockedPath?.Invoke(m.Path) == true);
                foreach (var (id, source) in attachments) Db.AttachSnapshotSource(id, source);
                if (imports.Count > 0 || upgrades.Count > 0 || attachments.Count > 0)
                    vis = SnapshotGalleryLogic.Reconcile(Db.Snapshots(), folderImages).Visible;
                return (vis, missing);
            });
            if (seq != _reloadSeq) return;
            _all = visible;
            _folderMissing = folderMissing;
            Render();
            // The pending moment belongs to this reload alone: a newer Open or Refresh has
            // already cleared it, and an older reload finishing late must not open anything.
            if (_pendingSeq == seq && _pendingMomentId is { } pending)
            {
                _pendingMomentId = null;
                if (_flat.FirstOrDefault(m => m.Id == pending) is { } moment) ShowLightbox(moment);
            }
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            if (seq != _reloadSeq) return;
            _pendingMomentId = null;
            Lumina.Diagnostics.Log.Error("Snapshots could not be loaded", e);
            Notify?.Invoke("Snapshots could not be loaded.");
        }
    }

    // ---------- rendering ----------

    SnapshotSort CurrentSort => SortBox.SelectedIndex switch { 1 => SnapshotSort.Oldest, 2 => SnapshotSort.Title, _ => SnapshotSort.Newest };

    void Render(bool keepScroll = false)
    {
        double scroll = Scroller.VerticalOffset;
        var shown = SnapshotGalleryLogic.Filter(_all, SearchBox.Text, ChipFavorites.IsChecked == true, IsHidden);
        CountLine.Text = SnapshotGalleryLogic.CountLine(
            SnapshotGalleryLogic.Filter(_all, null, false, IsHidden));

        List<(string? Heading, List<Db.Snapshot> Moments)> groups;
        if (GroupByTitle.IsChecked == true)
            groups = SnapshotGalleryLogic.GroupByTitle(shown).Select(g => ((string?)g.Title, g.Moments)).ToList();
        else
            groups = new() { (null, SnapshotGalleryLogic.Sort(shown, CurrentSort)) };
        _flat = groups.SelectMany(g => g.Moments).ToList();

        GroupsHost.Children.Clear();
        _tiles.Clear();
        _renderedWidth = GroupsHost.ActualWidth;
        double avail = _renderedWidth > 200 ? _renderedWidth : 1100;

        int budget = _shownCount;
        foreach (var (heading, moments) in groups)
        {
            if (budget <= 0) break;
            var take = moments.Take(budget).ToList();
            budget -= take.Count;
            if (heading != null)
                GroupsHost.Children.Add(new TextBlock
                {
                    Text = SnapshotGalleryLogic.GroupHeading(heading, moments.Count),
                    Style = (Style)FindResource("Lumina.Text.Section"),
                    Margin = new Thickness(0, GroupsHost.Children.Count == 0 ? 0 : 26, 0, 12),
                });
            foreach (var row in JustifiedRows(take, avail))
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, Gap) };
                foreach (var (moment, w, h) in row)
                {
                    var tile = CreateTile(moment, w, h,
                        onOpen: () => ShowLightbox(moment),
                        onPlay: () => PlayRequested?.Invoke(moment),
                        onFavorite: () => ToggleFavorite(moment),
                        onDelete: () => DeleteMoment(moment));
                    tile.Margin = new Thickness(0, 0, Gap, 0);
                    _tiles[moment.Id] = tile;
                    panel.Children.Add(tile);
                }
                GroupsHost.Children.Add(panel);
            }
        }

        UpdateEmptyState(shown.Count);
        if (keepScroll) Scroller.ScrollToVerticalOffset(scroll);
    }

    /// <summary>Rows at each picture's real aspect ratio, scaled so every full row fills the width exactly.</summary>
    static IEnumerable<List<(Db.Snapshot Moment, double W, double H)>> JustifiedRows(List<Db.Snapshot> moments, double avail)
    {
        var row = new List<Db.Snapshot>();
        double aspectSum = 0;
        foreach (var m in moments)
        {
            row.Add(m);
            aspectSum += Math.Clamp(m.Aspect, 0.5, 3.2);
            double height = (avail - Gap * row.Count) / aspectSum;
            if (height <= TargetRowHeight)
            {
                yield return row.Select(x => (x, Math.Clamp(x.Aspect, 0.5, 3.2) * height, height)).ToList();
                row = new List<Db.Snapshot>();
                aspectSum = 0;
            }
        }
        if (row.Count > 0)
        {
            double height = Math.Min(TargetRowHeight, (avail - Gap * row.Count) / Math.Max(aspectSum, 0.1));
            yield return row.Select(x => (x, Math.Clamp(x.Aspect, 0.5, 3.2) * height, height)).ToList();
        }
    }

    void UpdateEmptyState(int shownCount)
    {
        bool empty = shownCount == 0;
        EmptyBox.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        GroupsHost.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!empty) return;
        if (_all.Count == 0 && _folderMissing)
        {
            EmptyTitle.Text = "The snapshot folder is missing";
            EmptyBody.Text = "Nova Media could not find or open the folder snapshots are saved to. Check Settings, Snapshots, or take a snapshot and it will be created again.";
        }
        else if (_all.Count == 0)
        {
            EmptyTitle.Text = "No snapshots yet";
            EmptyBody.Text = "While a video plays, press S or the camera button in the player controls. The moment lands here with its title, scene time and dialogue, and one click takes you back to it.";
        }
        else if (ChipFavorites.IsChecked == true && SearchBox.Text.Trim().Length == 0)
        {
            EmptyTitle.Text = "No favorites yet";
            EmptyBody.Text = "Hover a snapshot and tap its star, or open it and add it to favorites from its menu; it will wait for you here.";
        }
        else
        {
            EmptyTitle.Text = "Nothing matches";
            EmptyBody.Text = "No snapshot title or dialogue line matches that search.";
        }
    }

    // ---------- tiles ----------

    /// <summary>
    /// One moment as a tile, shared with Home and the details page shelf. At rest it is a plain
    /// photo with only the title and time gradient; the favorite star and play button appear on
    /// hover (or keyboard focus) and leave with it.
    /// </summary>
    public static Border CreateTile(Db.Snapshot moment, double width, double height,
        Action onOpen, Action onPlay, Action? onFavorite = null, Action? onDelete = null)
    {
        var imageScale = new ScaleTransform(1, 1);
        var image = new Image { Stretch = Stretch.UniformToFill, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = imageScale };
        _ = LoadThumbAsync(image, moment.ImagePath, 640);

        var gradientTop = new GradientStop(Colors.Transparent, 0);
        var gradientBottom = new GradientStop(Color.FromArgb(0xB8, 0, 0, 0), 1);
        var overlay = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(12, 26, 12, 10),
            IsHitTestVisible = false,
            Background = new LinearGradientBrush(
                new GradientStopCollection { gradientTop, gradientBottom }, new Point(0, 0), new Point(0, 1)),
        };
        var overlayText = new StackPanel();
        overlayText.Children.Add(new TextBlock
        {
            Text = moment.Title ?? Path.GetFileNameWithoutExtension(moment.ImagePath),
            Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        // Resting: title and episode only. The scene time joins on hover, exactly once;
        // there is no timestamp chip anywhere on the tile.
        string restingSub = moment.Sub ?? "";
        string hoverSub = string.Join("  ·  ", new[] { moment.Sub, moment.PositionSec is { } p ? MediaItem.Clock(p) : "" }
            .Where(x => x.Length > 0));
        TextBlock? subBlock = null;
        if (hoverSub.Length > 0)
        {
            subBlock = new TextBlock
            {
                Text = restingSub,
                Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255)), FontSize = 12,
                Visibility = restingSub.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            };
            overlayText.Children.Add(subBlock);
        }
        TextBlock? dialogue = null;
        if (!string.IsNullOrWhiteSpace(moment.Dialogue))
        {
            dialogue = new TextBlock
            {
                Text = moment.Dialogue.Trim(), Foreground = Brushes.White, FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 36,
                FlowDirection = TextDirection.For(moment.Dialogue),
                Visibility = Visibility.Collapsed,
            };
            overlayText.Children.Add(dialogue);
        }
        overlay.Child = overlayText;

        var grid = new Grid();
        grid.Children.Add(image);
        grid.Children.Add(overlay);


        // The Resume / Continue watching tile language (Lumina.HeroCard): circular translucent
        // play glyph, accent-gradient ring, gentle art scale. Shared style, not a new invention.
        var ring = new Border
        {
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent, IsHitTestVisible = false,
        };
        grid.Children.Add(ring);
        var playIcon = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = Wpf.Ui.Controls.SymbolRegular.Play24, Filled = true, FontSize = 22,
            Foreground = Brushes.White, Margin = new Thickness(3, 0, 0, 0),
        };
        var play = new Button
        {
            Width = 52, Height = 52, Opacity = 0, Padding = new Thickness(0), MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand, Focusable = true,
            Style = TryStyle("Lumina.Btn.PlayGlyph"),
            Content = playIcon,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(0.85, 0.85),
        };
        System.Windows.Automation.AutomationProperties.SetName(play, "Play from here");
        play.Visibility = moment.CanReturn ? Visibility.Visible : Visibility.Collapsed;
        play.IsHitTestVisible = false;
        play.Click += (_, e) => { e.Handled = true; onPlay(); };
        grid.Children.Add(play);

        bool favorite = moment.Favorite;
        var starIcon = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = Wpf.Ui.Controls.SymbolRegular.Star24, Filled = favorite, FontSize = 17,
            Foreground = favorite ? new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x3D)) : Brushes.White,
        };
        var star = new Button
        {
            Width = 34, Height = 34, Opacity = 0, Padding = new Thickness(0), MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 8, 0, 0), Cursor = Cursors.Hand, Focusable = true,
            Style = TryStyle("Lumina.Btn.Secondary"),
            Content = starIcon,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(0.85, 0.85),
            ToolTip = favorite ? "Favorited" : "Add to favorites",
            Visibility = onFavorite != null ? Visibility.Visible : Visibility.Collapsed,
        };
        System.Windows.Automation.AutomationProperties.SetName(star, favorite ? "Remove from favorites" : "Add to favorites");
        star.IsHitTestVisible = false;
        star.Click += (_, e) =>
        {
            e.Handled = true;
            favorite = !favorite;
            starIcon.Filled = favorite;
            starIcon.Foreground = favorite ? new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x3D)) : Brushes.White;
            star.ToolTip = favorite ? "Favorited" : "Add to favorites";
            System.Windows.Automation.AutomationProperties.SetName(star, favorite ? "Remove from favorites" : "Add to favorites");
            onFavorite?.Invoke();
        };
        grid.Children.Add(star);

        var tile = new Border
        {
            Width = width, Height = height, CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x1E)),
            BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent,
            Child = grid, Focusable = true, Cursor = Cursors.Hand, Tag = moment,
        };
        void Clip() => tile.Clip = new RectangleGeometry(new Rect(0, 0, tile.Width, tile.Height), 14, 14);
        Clip();
        tile.SizeChanged += (_, _) => Clip();
        System.Windows.Automation.AutomationProperties.SetName(tile,
            (moment.Title ?? "Snapshot") + (moment.PositionSec is { } pp ? " at " + MediaItem.Clock(pp) : ""));

        void Reveal(bool on)
        {
            play.IsHitTestVisible = on;
            star.IsHitTestVisible = on;
            if (subBlock != null)
            {
                subBlock.Text = on ? hoverSub : restingSub;
                subBlock.Visibility = subBlock.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            if (dialogue != null) dialogue.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on) ring.SetResourceReference(Border.BorderBrushProperty, "Lumina.Brush.AccentGradient");
            else { ring.ClearValue(Border.BorderBrushProperty); ring.BorderBrush = Brushes.Transparent; }
            gradientTop.Color = on ? Color.FromArgb(0x59, 0, 0, 0) : Colors.Transparent;
            gradientBottom.Color = Color.FromArgb(on ? (byte)0xE6 : (byte)0xB8, 0, 0, 0);
            // One gentle ease for photo, play and star; instant when Windows animation is off.
            bool animate = SystemParameters.ClientAreaAnimation;
            void Fade(FrameworkElement el, double to)
            {
                if (!animate) { el.BeginAnimation(UIElement.OpacityProperty, null); el.Opacity = to; return; }
                var fade = new DoubleAnimationUsingKeyFrames();
                fade.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250)),
                    new KeySpline(0.16, 1, 0.3, 1)));
                el.BeginAnimation(UIElement.OpacityProperty, fade);
            }
            void Scale(ScaleTransform t, double to)
            {
                if (!animate)
                {
                    t.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    t.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    t.ScaleX = t.ScaleY = to;
                    return;
                }
                DoubleAnimationUsingKeyFrames Anim()
                {
                    var a = new DoubleAnimationUsingKeyFrames();
                    a.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600)),
                        new KeySpline(0.16, 1, 0.3, 1)));
                    return a;
                }
                t.BeginAnimation(ScaleTransform.ScaleXProperty, Anim());
                t.BeginAnimation(ScaleTransform.ScaleYProperty, Anim());
            }
            Fade(play, on ? 1 : 0);
            Fade(star, on ? 1 : 0);
            Scale((ScaleTransform)play.RenderTransform, on ? 1 : 0.85);
            Scale((ScaleTransform)star.RenderTransform, on ? 1 : 0.85);
            Scale(imageScale, on ? 1.04 : 1);
        }
        tile.Resources["ResetHover"] = (Action)(() => Reveal(false));
        bool KeyboardMode() => Window.GetWindow(tile) is { } w && FocusMode.GetKeyboard(w);
        // Keyboard focus reveals the controls exactly like hover, but only in keyboard mode:
        // a mouse click that hands the tile focus must not leave the hover state stuck on.
        foreach (var btn in new[] { play, star })
        {
            btn.GotKeyboardFocus += (_, _) => { if (KeyboardMode()) Reveal(true); };
            btn.LostKeyboardFocus += (_, _) =>
            {
                if (!tile.IsMouseOver && !(tile.IsKeyboardFocusWithin && KeyboardMode())) Reveal(false);
            };
        }
        tile.MouseEnter += (_, _) => Reveal(true);
        tile.MouseLeave += (_, _) =>
        {
            if (!(tile.IsKeyboardFocusWithin && KeyboardMode())) Reveal(false);
        };
        tile.GotKeyboardFocus += (_, _) =>
        {
            if (!KeyboardMode()) return;
            Reveal(true);
            tile.BorderBrush = (Brush?)Application.Current.TryFindResource("Lumina.Brush.Accent") ?? Brushes.White;
        };
        tile.LostKeyboardFocus += (_, _) =>
        {
            if (!tile.IsMouseOver) Reveal(false);
            tile.BorderBrush = Brushes.Transparent;
        };
        tile.MouseLeftButtonUp += (_, e) =>
        {
            // The play button sits on the tile; its click is its own, not an open.
            for (var d = e.OriginalSource as DependencyObject; d != null && d != tile; d = VisualTreeHelper.GetParent(d))
                if (d is Button) return;
            Reveal(false);   // never carry the hover state into the large view and back
            onOpen();
        };
        tile.KeyDown += (_, e) =>
        {
            if (e.OriginalSource is Button) return;   // the play button acts for itself
            if (e.Key is Key.Enter or Key.Space) { e.Handled = true; Reveal(false); onOpen(); }
            else if (e.Key == Key.Delete && onDelete != null) { e.Handled = true; onDelete(); }
        };
        return tile;
    }

    /// <summary>Hover chrome off, for navigation away from a tile and back.</summary>
    public static void ResetHover(Border? tile)
    {
        if (tile?.Resources["ResetHover"] is Action reset) reset();
    }

    static Style? TryStyle(string key) => Application.Current.TryFindResource(key) as Style;

    static async Task LoadThumbAsync(Image image, string path, int maxWidth)
    {
        var loaded = await Task.Run(() =>
            Conv.SharedImage.Convert(path, typeof(ImageSource), maxWidth, CultureInfo.InvariantCulture) as ImageSource);
        if (loaded != null) image.Source = loaded;
    }

    public bool FocusFirstTile()
    {
        var first = _flat.FirstOrDefault(m => _tiles.ContainsKey(m.Id));
        return first != null && _tiles[first.Id].Focus();
    }

    // ---------- toolbar ----------

    void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_quietSearch) return;
        _shownCount = BatchSize;
        Render();
    }

    void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (sender == GroupAll) AppSettings.Set("snapshots.grouping", "all");
        else if (sender == GroupByTitle) AppSettings.Set("snapshots.grouping", "by-title");
        _shownCount = BatchSize;
        Render();
    }
    void OnSortChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) Render(); }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var folder = SnapshotCaptureSettings.FromSettings().Folder;
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Notify?.Invoke("The snapshot folder could not be opened: " + folder);
        }
    }

    // ---------- actions ----------

    void ReplaceLocal(Db.Snapshot updated)
    {
        _all = _all.Select(m => m.Id == updated.Id ? updated : m).ToList();
        _flat = _flat.Select(m => m.Id == updated.Id ? updated : m).ToList();
        if (_lightboxMoment?.Id == updated.Id) _lightboxMoment = updated;
    }

    void ToggleFavorite(Db.Snapshot moment)
    {
        var updated = moment with { Favorite = !moment.Favorite };
        Db.SetSnapshotFavorite(moment.Id, updated.Favorite);
        ReplaceLocal(updated);
        // From a tile the star already flipped in place; a full re-render would drop the hover
        // state under the mouse. The favorites filter and the large view still re-render at once.
        if (ChipFavorites.IsChecked == true || Lightbox.Visibility == Visibility.Visible) Render(keepScroll: true);
        if (Lightbox.Visibility == Visibility.Visible) FillLightbox(updated, keepZoom: true);
        Changed?.Invoke();
    }

    void DeleteMoment(Db.Snapshot moment)
    {
        var owner = Window.GetWindow(this);
        if (!ConfirmDialog.Ask(owner, "Delete this snapshot?",
                $"\"{Path.GetFileName(moment.ImagePath)}\" will be moved to the Recycle Bin.", "Delete"))
            return;
        if (!RecycleFile(moment.ImagePath))
        {
            Notify?.Invoke("The snapshot could not be moved to the Recycle Bin, so it was kept.");
            return;
        }
        Db.DeleteSnapshot(moment.Id);
        _all.RemoveAll(m => m.Id == moment.Id);
        bool wasLightbox = Lightbox.Visibility == Visibility.Visible && _lightboxMoment?.Id == moment.Id;
        int index = _flat.FindIndex(m => m.Id == moment.Id);
        Render(keepScroll: true);
        if (wasLightbox)
        {
            if (_flat.Count == 0) CloseLightbox();
            else ShowLightbox(_flat[Math.Clamp(index, 0, _flat.Count - 1)]);
        }
        Changed?.Invoke();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOp
    {
        public IntPtr Hwnd; public uint Func; public string From; public string? To;
        public ushort Flags; public bool AnyAborted; public IntPtr NameMappings; public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref ShFileOp op);

    /// <summary>To the Recycle Bin, or not at all: a shell refusal keeps the file and is reported,
    /// never a silent permanent delete behind the user's back.</summary>
    static bool RecycleFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            var op = new ShFileOp
            {
                Func = 3, // FO_DELETE
                From = path + "\0\0",
                Flags = 0x40 | 0x10 | 0x400, // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI
            };
            return SHFileOperation(ref op) == 0 && !File.Exists(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---------- lightbox ----------

    void ShowLightbox(Db.Snapshot moment)
    {
        foreach (var tile in _tiles.Values) ResetHover(tile);
        _lightboxMoment = moment;
        Lightbox.Visibility = Visibility.Visible;
        FillLightbox(moment);
        if (LbPlay.Visibility == Visibility.Visible) LbPlay.Focus();
        else CloseBtn.Focus();
    }

    void FillLightbox(Db.Snapshot moment, bool keepZoom = false)
    {
        _lightboxMoment = moment;
        if (!keepZoom) _zoom = SnapshotLightboxLogic.Zoom.Fit;
        int seq = ++_lightboxSeq;
        bool imageThere = File.Exists(moment.ImagePath);
        LbNoImage.Visibility = imageThere ? Visibility.Collapsed : Visibility.Visible;
        LightboxImage.Source = null;
        if (imageThere) _ = LoadLightboxAsync(moment, seq);
        LayoutPhoto();
        ApplyZoom();
        if (!keepZoom) Crossfade();

        LbTitle.Text = SnapshotLightboxLogic.OverlayTitle(moment.Title, moment.ImagePath);
        var taken = DateTimeOffset.FromUnixTimeSeconds(moment.CreatedAt).LocalDateTime;
        LbMeta.Text = SnapshotLightboxLogic.OverlayMeta(
            moment.Sub,
            moment.PositionSec is { } pos ? "Scene " + MediaItem.Clock(pos) : null,
            taken.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture),
            Path.GetFileName(moment.ImagePath));
        bool hasDialogue = !string.IsNullOrWhiteSpace(moment.Dialogue);
        LbDialogue.Visibility = hasDialogue ? Visibility.Visible : Visibility.Collapsed;
        if (hasDialogue)
        {
            LbDialogue.Text = moment.Dialogue!.Trim();
            LbDialogue.FlowDirection = TextDirection.For(moment.Dialogue);
        }
        bool sourceGone = moment.CanReturn && !File.Exists(moment.SourcePath);
        LbPlay.Visibility = moment.CanReturn && !sourceGone ? Visibility.Visible : Visibility.Collapsed;
        LbLocate.Visibility = sourceGone ? Visibility.Visible : Visibility.Collapsed;
        // A known scene with no source file: say why matching did not attach one (ambiguous,
        // not in the library, locked), instead of a generic unknown. No scene is an import.
        bool knowsScene = !moment.CanReturn && moment.PositionSec != null && !string.IsNullOrWhiteSpace(moment.Title);
        SnapshotGalleryLogic.LibraryMatchStatus? match = null;
        if (knowsScene)
        {
            try
            {
                match = SnapshotGalleryLogic.MatchLibrary(
                    new ParsedSnapshotName(moment.Title!.Trim(), moment.Year, moment.Season,
                        moment.Episode, moment.PositionSec, null),
                    Db.List(), m => IsLockedPath?.Invoke(m.Path) == true).Status;
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
        }
        var note = SnapshotLightboxLogic.OverlayNote(moment.CanReturn, sourceGone, knowsScene, match);
        LbMissing.Visibility = note != null ? Visibility.Visible : Visibility.Collapsed;
        LbMissing.Text = note ?? "";
        LbFavorite.Header = moment.Favorite ? "Remove from favorites" : "Add to favorites";
        int i = _flat.FindIndex(m => m.Id == moment.Id);
        PrevBtn.Visibility = i > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextBtn.Visibility = i >= 0 && i < _flat.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        // Stepping can collapse the very button that had focus (Prev at the first moment, Play
        // for an import): hand focus to a visible control instead of dropping it entirely.
        if (Keyboard.FocusedElement is FrameworkElement focused && Lightbox.IsAncestorOf(focused)
            && focused.Visibility != Visibility.Visible)
        {
            if (LbPlay.Visibility == Visibility.Visible) LbPlay.Focus();
            else CloseBtn.Focus();
        }
    }

    async Task LoadLightboxAsync(Db.Snapshot moment, int seq)
    {
        var main = await Task.Run(() =>
            Conv.SharedImage.Convert(moment.ImagePath, typeof(ImageSource), 2560, CultureInfo.InvariantCulture) as ImageSource);
        if (seq != _lightboxSeq) return;
        if (main == null) LbNoImage.Visibility = Visibility.Visible;
        else
        {
            LightboxImage.Source = main;
            // The loaded bitmap is the truth about the picture's shape; the recorded size can
            // be missing or stale, and a wrong aspect would stretch the photo.
            if (main is BitmapSource bmp && bmp.PixelHeight > 0)
            {
                _loadedAspect = (double)bmp.PixelWidth / bmp.PixelHeight;
                _loadedAspectFor = moment.Id;
                LayoutPhoto();
                ApplyZoom();
            }
        }
    }

    /// <summary>Restrained crossfade between moments, following the app motion tokens; instant when Windows animation is off.</summary>
    void Crossfade()
    {
        if (!SystemParameters.ClientAreaAnimation) { PhotoFrame.Opacity = 1; return; }
        var fade = new DoubleAnimation(0.35, 1, new Duration(TimeSpan.FromMilliseconds(200)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        PhotoFrame.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>The photo at its real aspect, centred with breathing room; never stretched.</summary>
    void LayoutPhoto()
    {
        if (_lightboxMoment is not { } m || Stage.ActualWidth < 50 || Stage.ActualHeight < 50) return;
        double aspect = Math.Clamp(_loadedAspectFor == m.Id && _loadedAspect is { } loaded ? loaded : m.Aspect, 0.2, 5);
        _fitW = Math.Min(Stage.ActualWidth, Stage.ActualHeight * aspect);
        _fitH = _fitW / aspect;
        PhotoFrame.Width = _fitW;
        PhotoFrame.Height = _fitH;
        PhotoInner.Clip = new RectangleGeometry(new Rect(0, 0, _fitW, _fitH), 14, 14);
        LbInfo.Width = SnapshotLightboxLogic.InfoWidth(_fitW, Stage.ActualWidth);
    }

    void ApplyZoom()
    {
        _zoom = SnapshotLightboxLogic.ClampPan(_zoom, _fitW, _fitH, Stage.ActualWidth, Stage.ActualHeight);
        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(_zoom.Scale, _zoom.Scale));
        group.Children.Add(new TranslateTransform(_zoom.X, _zoom.Y));
        PhotoFrame.RenderTransform = group;
        Stage.Cursor = _zoom.IsFit ? Cursors.Arrow : _dragging ? Cursors.SizeAll : Cursors.Hand;
    }

    // ---------- zoom and pan ----------

    void OnStageWheel(object sender, MouseWheelEventArgs e)
    {
        var p = e.GetPosition(Stage);
        _zoom = SnapshotLightboxLogic.ZoomAt(_zoom, Math.Pow(1.0015, e.Delta),
            p.X - Stage.ActualWidth / 2, p.Y - Stage.ActualHeight / 2,
            _fitW, _fitH, Stage.ActualWidth, Stage.ActualHeight);
        ApplyZoom();
        e.Handled = true;
    }

    static bool FromButton(object source)
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is Button) return true;
        return false;
    }

    void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (FromButton(e.OriginalSource)) return;
        if (e.ClickCount == 2)
        {
            if (_zoom.IsFit && _lightboxMoment is { } m)
            {
                double natural = m.Width ?? (LightboxImage.Source as BitmapSource)?.PixelWidth ?? 0;
                double scale = SnapshotLightboxLogic.ActualScale(natural, _fitW);
                var p = e.GetPosition(Stage);
                _zoom = SnapshotLightboxLogic.ZoomAt(_zoom, scale,
                    p.X - Stage.ActualWidth / 2, p.Y - Stage.ActualHeight / 2,
                    _fitW, _fitH, Stage.ActualWidth, Stage.ActualHeight);
            }
            else _zoom = SnapshotLightboxLogic.Zoom.Fit;
            ApplyZoom();
            e.Handled = true;
            return;
        }
        if (_zoom.IsFit) return;
        _dragging = true;
        _dragStart = e.GetPosition(Stage);
        _dragZoom = _zoom;
        Stage.CaptureMouse();
        ApplyZoom();
        e.Handled = true;
    }

    void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Stage);
        _zoom = SnapshotLightboxLogic.ClampPan(
            _dragZoom with { X = _dragZoom.X + p.X - _dragStart.X, Y = _dragZoom.Y + p.Y - _dragStart.Y },
            _fitW, _fitH, Stage.ActualWidth, Stage.ActualHeight);
        ApplyZoom();
    }

    void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Stage.ReleaseMouseCapture();
        ApplyZoom();
        e.Handled = true;
    }

    void CloseLightbox()
    {
        _zoom = SnapshotLightboxLogic.Zoom.Fit;
        Lightbox.Visibility = Visibility.Collapsed;
        foreach (var t in _tiles.Values) ResetHover(t);
        // Focus returns to the tile only for keyboard users; for the mouse it would leave
        // the hover chrome stuck on a tile the pointer is not over.
        if (_lightboxMoment is { } m && _tiles.TryGetValue(m.Id, out var tile)
            && Window.GetWindow(this) is { } w && FocusMode.GetKeyboard(w)) tile.Focus();
        else Keyboard.ClearFocus();
        _lightboxMoment = null;
    }

    void StepLightbox(int dir)
    {
        if (_lightboxMoment is not { } m) return;
        int i = _flat.FindIndex(x => x.Id == m.Id) + dir;
        if (i >= 0 && i < _flat.Count) FillLightbox(_flat[i]);
    }

    void OnMore(object sender, RoutedEventArgs e)
    {
        LbMenu.PlacementTarget = LbMore;
        LbMenu.IsOpen = true;
    }
    void OnCloseLightbox(object sender, RoutedEventArgs e) => CloseLightbox();
    void OnPrev(object sender, RoutedEventArgs e) => StepLightbox(-1);
    void OnNext(object sender, RoutedEventArgs e) => StepLightbox(1);

    void OnPlayFromHere(object sender, RoutedEventArgs e)
    {
        if (_lightboxMoment is not { } m) return;
        CloseLightbox();
        PlayRequested?.Invoke(m);
    }

    void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_lightboxMoment is not { } m) return;
        try
        {
            if (Conv.SharedImage.Convert(m.ImagePath, typeof(ImageSource), 0, CultureInfo.InvariantCulture) is BitmapSource bmp)
            {
                Clipboard.SetImage(bmp);
                Notify?.Invoke("Snapshot copied.");
            }
            else Notify?.Invoke("The snapshot could not be copied.");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException or IOException or ArgumentException)
        {
            Notify?.Invoke("The snapshot could not be copied.");
        }
    }

    void OnReveal(object sender, RoutedEventArgs e)
    {
        if (_lightboxMoment is not { } m) return;
        try
        {
            if (!Lumina.Windows.Explorer.CanReveal(m.ImagePath))
            {
                Notify?.Invoke("The snapshot file is not there right now.");
                return;
            }
            Lumina.Windows.Explorer.Reveal(m.ImagePath);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Notify?.Invoke("The snapshot folder could not be opened.");
        }
    }

    void OnFavorite(object sender, RoutedEventArgs e)
    {
        if (_lightboxMoment is { } m) ToggleFavorite(m);
    }

    void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_lightboxMoment is { } m) DeleteMoment(m);
    }

    void OnLocate(object sender, RoutedEventArgs e)
    {
        if (_lightboxMoment is not { } m) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Locate the video this snapshot came from",
            Filter = "Video|*.mkv;*.mp4;*.m4v;*.mov;*.avi;*.ts;*.m2ts;*.mts;*.webm;*.wmv;*.iso;*.flv|All files|*.*",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        Db.RelinkSnapshot(m.Id, dlg.FileName);
        var updated = m with { SourcePath = dlg.FileName };
        ReplaceLocal(updated);
        Render(keepScroll: true);
        FillLightbox(updated);
        Changed?.Invoke();
    }

    // ---------- keyboard ----------

    /// <summary>Esc in the large view: reset zoom first, then close. True when it was consumed.</summary>
    public bool HandleEscape()
    {
        if (!IsLightboxOpen || LbMenu.IsOpen) return false;
        if (!_zoom.IsFit) { _zoom = SnapshotLightboxLogic.Zoom.Fit; ApplyZoom(); }
        else CloseLightbox();
        return true;
    }

    void OnPageKey(object sender, KeyEventArgs e)
    {
        if (LbMenu.IsOpen) return;   // keys belong to the overflow menu while it is up
        if (Lightbox.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Tab)
            {
                // Focus stays inside the large view while it is open.
                var stops = new FrameworkElement[] { PrevBtn, NextBtn, CloseBtn, LbLocate, LbPlay, LbMore }
                    .Where(b => b.Visibility == Visibility.Visible && b.IsEnabled).ToList();
                if (stops.Count > 0)
                {
                    int at = stops.FindIndex(b => b.IsKeyboardFocused);
                    bool back = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                    stops[at < 0 ? 0 : (at + (back ? stops.Count - 1 : 1)) % stops.Count].Focus();
                }
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case Key.Escape:
                    if (!_zoom.IsFit) { _zoom = SnapshotLightboxLogic.Zoom.Fit; ApplyZoom(); }
                    else CloseLightbox();
                    e.Handled = true; break;
                case Key.Left: StepLightbox(-1); e.Handled = true; break;
                case Key.Right: StepLightbox(1); e.Handled = true; break;
                case Key.Delete: if (_lightboxMoment is { } m) DeleteMoment(m); e.Handled = true; break;
                case Key.F: if (_lightboxMoment is { } fav) ToggleFavorite(fav); e.Handled = true; break;
            }
            return;
        }
        if (Keyboard.FocusedElement == SearchBox) return;
        if (Keyboard.FocusedElement is not Border { Tag: Db.Snapshot current }) return;
        int i = _flat.FindIndex(m => m.Id == current.Id);
        if (i < 0) return;
        int target = e.Key switch
        {
            Key.Left => i - 1,
            Key.Right => i + 1,
            Key.Up => NearestInRow(i, -1),
            Key.Down => NearestInRow(i, 1),
            _ => -1,
        };
        if (target >= 0 && target < _flat.Count && _tiles.TryGetValue(_flat[target].Id, out var tile))
        {
            tile.Focus();
            tile.BringIntoView();
            e.Handled = true;
        }
    }

    /// <summary>The tile nearest in x on the row above or below, by where tiles actually landed.</summary>
    int NearestInRow(int index, int dir)
    {
        if (!_tiles.TryGetValue(_flat[index].Id, out var from)) return -1;
        var fromPos = from.TranslatePoint(new Point(from.Width / 2, from.Height / 2), GroupsHost);
        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = 0; i < _flat.Count; i++)
        {
            if (i == index || !_tiles.TryGetValue(_flat[i].Id, out var tile)) continue;
            var pos = tile.TranslatePoint(new Point(tile.Width / 2, tile.Height / 2), GroupsHost);
            double dy = (pos.Y - fromPos.Y) * dir;
            if (dy < 20) continue;
            double score = dy * 4 + Math.Abs(pos.X - fromPos.X);
            if (score < bestScore) { bestScore = score; best = i; }
        }
        return best;
    }
}
