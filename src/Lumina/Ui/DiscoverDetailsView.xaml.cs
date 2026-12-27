using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lumina.Discover;
using Lumina.Library;

namespace Lumina;

/// <summary>
/// Completely independent detail view for Discover items (no dependency on local file-centric DetailsPage logic).
/// Designed with an extensible ActionsPanel so Phase 2/3 can plug in Play Online / Download cleanly.
/// </summary>
public partial class DiscoverDetailsView : UserControl
{
    public event Action? BackRequested;
    public event Action? HeaderFocusRequested;
    public event Action<LibraryEntry>? PlayFromLibraryRequested;
    public event Action<string, string>? TrailerRequested;
    public event Action? TrailerCancelRequested;

    bool _trailerLoading;
    bool _detailLoaded;

    CatalogItem? _seedItem;
    CatalogDetail? _detail;
    LibraryEntry? _localMatch;
    CancellationTokenSource? _cts;
    CancellationTokenSource? _epCts;
    bool _castExpanded;
    bool _episodesExpanded;

    public DiscoverDetailsView()
    {
        InitializeComponent();
    }

    /// <summary>Silently warms detail metadata, backdrop, and logo in cache so opening a poster feels instant.</summary>
    public static void PrefetchItem(CatalogItem item)
    {
        if (item == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var bgTask = !string.IsNullOrWhiteSpace(item.BackdropUrl)
                    ? DiscoverImageCache.Default.GetOrDownloadAsync(item.BackdropUrl)
                    : Task.FromResult<string?>(null);
                var detail = await CatalogService.LoadDetailAsync(item).ConfigureAwait(false);
                if (detail?.LogoUrl is { Length: > 0 } logoUrl)
                    _ = DiscoverImageCache.Default.GetOrDownloadAsync(logoUrl);
                await bgTask.ConfigureAwait(false);
            }
            catch { }
        });
    }

    public async Task ShowAsync(CatalogItem item)
    {
        CancelAll();
        bool isNewTitle = _seedItem?.Key != item.Key;
        _seedItem = item;
        _detail = null;
        _detailLoaded = false;
        _localMatch = null;
        SmoothScroll.SnapTo(Scroller, 0);

        if (isNewTitle)
        {
            PosterImg.Source = null;
            PosterImg.Tag = null;
            BackdropImg.Source = null;
            BackdropImg.Tag = null;
            LogoImg.Source = null;
            LogoImg.Tag = null;
            TitleText.Visibility = Visibility.Hidden;
            LogoImg.Visibility = Visibility.Collapsed;
            TaglineText.Visibility = Visibility.Hidden;
            GenresLine.Visibility = Visibility.Hidden;
            MetaLineHost.Children.Clear();
            OverviewText.Text = "";
            TrailerBtn.Visibility = Visibility.Collapsed;
            PlayLocalBtn.Visibility = Visibility.Collapsed;
            EpisodesToggleBtn.Visibility = Visibility.Collapsed;
            CastToggleBtn.Visibility = Visibility.Collapsed;
        }

        // Start poster immediately (cached from Discover card) — zero blank flash.
        if (!string.IsNullOrWhiteSpace(item.LocalPosterPath) && File.Exists(item.LocalPosterPath))
        {
            ApplyBitmap(PosterImg, item.LocalPosterPath, 440, () => PosterFallback.Visibility = Visibility.Collapsed);
            PosterImg.Tag = item.PosterUrl;
        }
        else
        {
            PosterFallback.Text = item.Title;
            PosterFallback.Visibility = Visibility.Visible;
            LoadImageInto(PosterImg, item.PosterUrl, 440, () => PosterFallback.Visibility = Visibility.Collapsed, clearPrevious: false);
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        // Start Backdrop download RIGHT NOW in parallel with detail metadata (don't wait 400ms to start it!).
        if (!string.IsNullOrWhiteSpace(item.BackdropUrl))
        {
            LoadImageInto(BackdropImg, item.BackdropUrl, 1280, clearPrevious: false);
        }

        // Hide right column until metadata + logo are ready so everything appears together in ONE cohesive frame.
        InfoColumnFade(0);
        LoadingView.Visibility = Visibility.Visible;
        ErrorView.Visibility = Visibility.Collapsed;
        ContentHost.Visibility = Visibility.Visible;
        _castExpanded = false;
        _episodesExpanded = false;
        CastDrawer.Visibility = Visibility.Collapsed;
        SeasonsSection.Visibility = Visibility.Collapsed;
        SeasonTabs.Children.Clear();
        EpisodesList.ItemsSource = null;

        try
        {
            var detail = await CatalogService.LoadDetailAsync(item, ct);
            if (ct.IsCancellationRequested) return;
            if (detail == null)
            {
                LoadingView.Visibility = Visibility.Collapsed;
                ErrorText.Text = "Could not load details for this title.";
                ErrorView.Visibility = Visibility.Visible;
                return;
            }

            // If this title has a logo, wait briefly (up to 1.2s) for it so logo + tagline + buttons reveal together with ZERO pop-in.
            string? logoPath = null;
            if (!string.IsNullOrWhiteSpace(detail.LogoUrl))
            {
                logoPath = DiscoverImageCache.Default.TryGetExisting(detail.LogoUrl);
                if (logoPath == null)
                {
                    try
                    {
                        using var logoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        logoCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
                        logoPath = await DiscoverImageCache.Default.GetOrDownloadAsync(detail.LogoUrl, logoCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
            }
            if (ct.IsCancellationRequested) return;

            _detail = detail;
            _localMatch = CatalogService.FindLocalMatch(detail.Item);
            PopulateHeader(detail.Item, detail, logoPath);
            _detailLoaded = true;
            PopulateCast(detail.Cast, ct);
            _ = PopulateSeasonsAsync(detail, ct); // episodes are collapsed by default — don't delay hero reveal!

            LoadingView.Visibility = Visibility.Collapsed;
            InfoColumnFade(1, animate: true);
            if (Window.GetWindow(this) is { } w && FocusMode.GetKeyboard(w))
            {
                _ = Dispatcher.BeginInvoke(FocusPrimaryAction, DispatcherPriority.Loaded);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            LoadingView.Visibility = Visibility.Collapsed;
            _detailLoaded = true;
            ErrorText.Text = ex is HttpRequestException hre && hre.StatusCode != null
                ? $"Could not load details (HTTP {(int)hre.StatusCode})."
                : "Could not load details right now. Check your connection.";
            ErrorView.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Deterministic D-Pad / arrow navigation for DiscoverDetailsView:
    /// BackBtn <-> Actions (PlayLocalBtn / TrailerBtn) <-> Toggle buttons (Episodes / Cast) <-> SeasonTabs <-> EpisodesList <-> CastList.
    /// Clamps cleanly at the bottom and top so pressing Down on the last row never scrolls needlessly.
    /// </summary>
    public bool HandleArrowNavigation(System.Windows.Input.Key key, UIElement focused)
    {
        if (key is not (System.Windows.Input.Key.Up or System.Windows.Input.Key.Down or System.Windows.Input.Key.Left or System.Windows.Input.Key.Right))
            return false;

        var actions = new[] { PlayLocalBtn, TrailerBtn, EpisodesToggleBtn, CastToggleBtn }.Where(b => b.IsVisible && b.IsEnabled).Cast<FrameworkElement>().ToList();
        var seasons = SeasonTabs.IsVisible
            ? SeasonTabs.Children.OfType<RadioButton>().Where(r => r.IsVisible && r.IsEnabled).Cast<FrameworkElement>().ToList()
            : new List<FrameworkElement>();
        bool epsOpen = _episodesExpanded && SeasonsSection.Visibility == Visibility.Visible && EpisodesList.Items.Count > 0;
        bool castOpen = _castExpanded && CastDrawer.Visibility == Visibility.Visible && CastList.Items.Count > 0;

        // Helper: focus element and smoothly scroll ONLY when actually moving vertically.
        bool MoveTo(FrameworkElement? el)
        {
            if (el == null) return true; // clamp cleanly without scrolling!
            el.Focus();
            System.Windows.Input.Keyboard.Focus(el);
            ScrollTargetIntoView(el);
            return true;
        }

        // 1. BackBtn
        if (ReferenceEquals(focused, BackBtn) || BackBtn.IsKeyboardFocusWithin)
        {
            if (key == System.Windows.Input.Key.Up) { HeaderFocusRequested?.Invoke(); return true; }
            if (key == System.Windows.Input.Key.Down && actions.Count > 0) return MoveTo(actions[0]);
            return true;
        }

        // 2. Unified actions row (PlayLocalBtn / TrailerBtn / EpisodesToggleBtn / CastToggleBtn)
        int actIdx = actions.FindIndex(a => ReferenceEquals(a, focused) || a.IsKeyboardFocusWithin);
        if (actIdx >= 0)
        {
            if (key == System.Windows.Input.Key.Left) return MoveTo(actions[Math.Max(0, actIdx - 1)]);
            if (key == System.Windows.Input.Key.Right) return MoveTo(actions[Math.Min(actions.Count - 1, actIdx + 1)]);
            if (key == System.Windows.Input.Key.Up) return MoveTo(BackBtn);
            if (key == System.Windows.Input.Key.Down)
            {
                if (epsOpen && seasons.Count > 0) return MoveTo(seasons.FirstOrDefault(s => s is RadioButton { IsChecked: true }) ?? seasons[0]);
                if (epsOpen) return FocusListItem(EpisodesList, EpisodesList.SelectedIndex >= 0 ? EpisodesList.SelectedIndex : 0);
                if (castOpen) return FocusListItem(CastList, CastList.SelectedIndex >= 0 ? CastList.SelectedIndex : 0);
                return true; // clamp at bottom — no scroll!
            }
            return true;
        }

        // 3. Season tabs row
        int sIdx = seasons.FindIndex(s => ReferenceEquals(s, focused) || s.IsKeyboardFocusWithin);
        if (sIdx >= 0)
        {
            if (key == System.Windows.Input.Key.Left) return MoveTo(seasons[Math.Max(0, sIdx - 1)]);
            if (key == System.Windows.Input.Key.Right) return MoveTo(seasons[Math.Min(seasons.Count - 1, sIdx + 1)]);
            if (key == System.Windows.Input.Key.Up) return MoveTo(actions.FirstOrDefault() ?? (FrameworkElement)BackBtn);
            if (key == System.Windows.Input.Key.Down)
            {
                if (epsOpen) return FocusListItem(EpisodesList, EpisodesList.SelectedIndex >= 0 ? EpisodesList.SelectedIndex : 0);
                if (castOpen) return FocusListItem(CastList, CastList.SelectedIndex >= 0 ? CastList.SelectedIndex : 0);
                return true;
            }
            return true;
        }

        // 4. Episodes horizontal list
        if (EpisodesList.IsKeyboardFocusWithin || ReferenceEquals(focused, EpisodesList))
        {
            if (key == System.Windows.Input.Key.Up)
                return MoveTo(seasons.FirstOrDefault(s => s is RadioButton { IsChecked: true }) ?? seasons.FirstOrDefault() ?? actions.FirstOrDefault());
            if (key == System.Windows.Input.Key.Down)
            {
                if (castOpen) return FocusListItem(CastList, CastList.SelectedIndex >= 0 ? CastList.SelectedIndex : 0);
                return true; // clamp at bottom — DO NOT scroll!
            }
            if (key is System.Windows.Input.Key.Left or System.Windows.Input.Key.Right)
            {
                int cur = Math.Max(0, EpisodesList.SelectedIndex);
                int next = Math.Clamp(cur + (key == System.Windows.Input.Key.Right ? 1 : -1), 0, EpisodesList.Items.Count - 1);
                if (next != cur) FocusListItem(EpisodesList, next);
                return true;
            }
        }

        // 5. Cast horizontal list (lowest section — Down ALWAYS clamps with zero scroll!)
        if (CastList.IsKeyboardFocusWithin || ReferenceEquals(focused, CastList))
        {
            if (key == System.Windows.Input.Key.Down)
                return true; // already at bottom — NEVER scroll!
            if (key == System.Windows.Input.Key.Up)
            {
                if (epsOpen) return FocusListItem(EpisodesList, EpisodesList.SelectedIndex >= 0 ? EpisodesList.SelectedIndex : 0);
                return MoveTo(actions.LastOrDefault() ?? (FrameworkElement)BackBtn);
            }
            if (key is System.Windows.Input.Key.Left or System.Windows.Input.Key.Right)
            {
                int cur = Math.Max(0, CastList.SelectedIndex);
                int next = Math.Clamp(cur + (key == System.Windows.Input.Key.Right ? 1 : -1), 0, CastList.Items.Count - 1);
                if (next != cur) FocusListItem(CastList, next);
                return true;
            }
        }

        return false;
    }

    bool FocusListItem(ListBox list, int index)
    {
        if (list.Items.Count == 0) return true;
        index = Math.Clamp(index, 0, list.Items.Count - 1);
        list.SelectedIndex = index;
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem lbi)
        {
            lbi.IsSelected = true;
            lbi.Focus();
            System.Windows.Input.Keyboard.Focus(lbi);
            ScrollTargetIntoView(lbi);
            // Also keep horizontal scroll synced smoothly.
            if (FindDescendant<ScrollViewer>(list) is { ScrollableWidth: > 0 } hsv)
            {
                try
                {
                    double tgtX = SmoothScroll.TargetOffset(hsv, horizontal: true);
                    double left = lbi.TranslatePoint(new Point(0, 0), hsv).X - 16 - (tgtX - hsv.HorizontalOffset);
                    double right = left + lbi.ActualWidth + 32;
                    if (right > hsv.ViewportWidth) SmoothScroll.To(hsv, tgtX + (right - hsv.ViewportWidth), horizontal: true, speed: 15.0);
                    else if (left < 0) SmoothScroll.To(hsv, tgtX + left, horizontal: true, speed: 15.0);
                }
                catch { }
            }
            return true;
        }
        list.ScrollIntoView(list.Items[index]);
        return true;
    }

    void ScrollTargetIntoView(FrameworkElement fe)
    {
        if (Scroller.ScrollableHeight <= 0) return;
        if (ReferenceEquals(fe, BackBtn))
        {
            SmoothScroll.To(Scroller, 0, horizontal: false, speed: 15.0);
            return;
        }
        try
        {
            double curY = Scroller.VerticalOffset;
            double tgtY = SmoothScroll.TargetOffset(Scroller, horizontal: false);
            double remY = tgtY - curY;
            double top = fe.TranslatePoint(new Point(0, 0), Scroller).Y - 20 - remY;
            double bottom = fe.TranslatePoint(new Point(0, fe.ActualHeight), Scroller).Y + 28 - remY;
            if (bottom > Scroller.ViewportHeight)
                SmoothScroll.To(Scroller, tgtY + (bottom - Scroller.ViewportHeight), horizontal: false, speed: 15.0);
            else if (top < 0)
                SmoothScroll.To(Scroller, tgtY + top, horizontal: false, speed: 15.0);
        }
        catch { }
    }

    /// <summary>Focuses Watch Trailer when available, otherwise Play from Library, or Back once details have loaded.</summary>
    public bool FocusPrimaryAction()
    {
        if (TrailerBtn.IsVisible && TrailerBtn.IsEnabled)
        {
            TrailerBtn.Focus();
            System.Windows.Input.Keyboard.Focus(TrailerBtn);
            return true;
        }
        if (PlayLocalBtn.IsVisible && PlayLocalBtn.IsEnabled)
        {
            PlayLocalBtn.Focus();
            System.Windows.Input.Keyboard.Focus(PlayLocalBtn);
            return true;
        }
        // Avoid flashing focus on "Back to Discover" while details/TrailerKey are still loading.
        if (!_detailLoaded) return false;
        BackBtn.Focus();
        System.Windows.Input.Keyboard.Focus(BackBtn);
        return true;
    }

    public void SetTrailerLoading(bool loading)
    {
        _trailerLoading = loading;
        TrailerIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        TrailerSpinner.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        TrailerBtnText.Text = loading ? "Cancel" : "Watch Trailer";
    }

    public void CancelAll()
    {
        if (_trailerLoading)
        {
            SetTrailerLoading(false);
            TrailerCancelRequested?.Invoke();
        }
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        try { _epCts?.Cancel(); } catch { }
        _epCts?.Dispose();
        _epCts = null;
    }

    void PopulateHeader(CatalogItem item, CatalogDetail? detail, string? readyLogoPath = null)
    {
        TitleText.Text = item.Title;
        PosterFallback.Text = item.Title;
        PosterFallback.Visibility = Visibility.Visible;
        SourceBadge.Visibility = item.Source == CatalogSource.Cinemeta ? Visibility.Visible : Visibility.Collapsed;
        SourceBadgeText.Text = item.Source == CatalogSource.Cinemeta ? "Cinemeta · English" : "";
        OverviewText.Text = string.IsNullOrWhiteSpace(item.Overview) ? "No overview available." : item.Overview;
        TaglineText.Text = detail?.Tagline ?? "";
        TaglineText.Visibility = string.IsNullOrWhiteSpace(detail?.Tagline) ? Visibility.Hidden : Visibility.Visible;

        // Clean inline metadata line (no noisy bordered chips): 2026  ·  2h 25m  ·  PG-13  ·  ★ 8.4
        MetaLineHost.Children.Clear();
        var parts = new List<string>();
        if (item.Year is > 0) parts.Add(item.Year.Value.ToString());
        if (detail?.RuntimeMinutes is > 0)
        {
            var rm = detail.RuntimeMinutes.Value;
            parts.Add(rm >= 60 ? $"{rm / 60}h {rm % 60}m" : $"{rm}m");
        }
        if (!string.IsNullOrWhiteSpace(detail?.Certification)) parts.Add(detail.Certification!);

        void AddSep()
        {
            var sep = new TextBlock { Text = "·", FontSize = 14, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.6 };
            sep.SetResourceReference(TextBlock.ForegroundProperty, "Lumina.Brush.TextMuted");
            MetaLineHost.Children.Add(sep);
        }

        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0) AddSep();
            var tb = new TextBlock { Text = parts[i], FontSize = 14, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "Lumina.Brush.Text");
            MetaLineHost.Children.Add(tb);
        }

        if (item.Rating > 0)
        {
            if (MetaLineHost.Children.Count > 0) AddSep();
            var star = new System.Windows.Shapes.Path
            {
                Data = System.Windows.Media.Geometry.Parse("M 5,0 L 6.45,3.25 L 10,3.6 L 7.3,6.05 L 8.05,9.55 L 5,7.75 L 1.95,9.55 L 2.7,6.05 L 0,3.6 L 3.55,3.25 Z"),
                Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xC5, 0x18)),
                Width = 13,
                Height = 13,
                Stretch = System.Windows.Media.Stretch.Uniform,
                Margin = new Thickness(0, -0.5, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var ratingTb = new TextBlock
            {
                Text = $"{item.Rating:0.0}",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                LineHeight = 16,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ratingTb.SetResourceReference(TextBlock.ForegroundProperty, "Lumina.Brush.Text");
            MetaLineHost.Children.Add(star);
            MetaLineHost.Children.Add(ratingTb);
        }

        var genreText = string.Join("  ·  ", item.Genres.Take(4));
        GenresLine.Text = genreText;
        GenresLine.Visibility = genreText.Length > 0 ? Visibility.Visible : Visibility.Hidden;

        // Action area: real Play from Library when present locally; otherwise honest status only (no fake buttons).
        bool inLib = _localMatch != null || item.InLibrary;
        LibraryBadge.Visibility = inLib ? Visibility.Visible : Visibility.Collapsed;
        PlayLocalBtn.Visibility = _localMatch != null ? Visibility.Visible : Visibility.Collapsed;
        NotInLibraryNotice.Visibility = _localMatch == null ? Visibility.Visible : Visibility.Collapsed;
        TrailerBtn.Visibility = !string.IsNullOrWhiteSpace(detail?.TrailerKey) ? Visibility.Visible : Visibility.Collapsed;

        // Upgrade poster/backdrop cleanly in place WITHOUT clearing the already-visible cached poster.
        LoadImageInto(PosterImg, item.PosterUrl, 440, () => PosterFallback.Visibility = Visibility.Collapsed, clearPrevious: false);
        LoadImageInto(BackdropImg, item.BackdropUrl ?? item.PosterUrl, 1280, clearPrevious: false);
        if (readyLogoPath != null && File.Exists(readyLogoPath))
        {
            TitleText.Visibility = Visibility.Hidden;
            LogoImg.Visibility = Visibility.Visible;
            ApplyBitmap(LogoImg, readyLogoPath, 420, null, onFailed: () =>
            {
                LogoImg.Visibility = Visibility.Collapsed;
                TitleText.Visibility = Visibility.Visible;
            });
            LogoImg.Tag = detail?.LogoUrl;
        }
        else if (detail == null)
        {
            TitleText.Visibility = Visibility.Hidden;
            LogoImg.Visibility = Visibility.Collapsed;
            LogoImg.Source = null;
        }
        else if (!string.IsNullOrWhiteSpace(detail.LogoUrl))
        {
            TitleText.Visibility = Visibility.Hidden;
            LogoImg.Visibility = Visibility.Visible;
            LoadImageInto(LogoImg, detail.LogoUrl, 420, onFailed: () =>
            {
                LogoImg.Visibility = Visibility.Collapsed;
                TitleText.Visibility = Visibility.Visible;
            }, clearPrevious: false);
        }
        else
        {
            TitleText.Visibility = Visibility.Visible;
            LogoImg.Visibility = Visibility.Collapsed;
            LogoImg.Source = null;
        }
    }

    void PopulateCast(IReadOnlyList<CatalogCastMember> cast, CancellationToken ct)
    {
        _castExpanded = false;
        CastDrawer.Visibility = Visibility.Collapsed;
        CastDrawer.Opacity = 0;
        CastDrawerShift.Y = -10;
        CastChevronRot.Angle = -90;

        if (cast.Count == 0)
        {
            CastToggleBtn.Visibility = Visibility.Collapsed;
            return;
        }
        CastToggleLabel.Text = $"Cast and crew ({cast.Count})";
        CastList.ItemsSource = cast;
        CastToggleBtn.Visibility = Visibility.Visible;

        var pending = new List<CatalogCastMember>();
        foreach (var member in cast)
        {
            if (string.IsNullOrWhiteSpace(member.PhotoUrl)) continue;
            var hit = DiscoverImageCache.Default.TryGetExisting(member.PhotoUrl);
            if (hit != null) member.LocalPhotoPath = hit;
            else pending.Add(member);
        }
        if (pending.Count == 0) return;

        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(4, 4);
            await Task.WhenAll(pending.Select(async member =>
            {
                try
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var path = await DiscoverImageCache.Default.GetOrDownloadAsync(member.PhotoUrl, ct).ConfigureAwait(false);
                        if (path != null && !ct.IsCancellationRequested)
                            _ = Dispatcher.BeginInvoke(() => member.LocalPhotoPath = path, DispatcherPriority.Background);
                    }
                    finally { gate.Release(); }
                }
                catch (OperationCanceledException) { }
            })).ConfigureAwait(false);
        }, ct);
    }

    void OnToggleEpisodes(object sender, RoutedEventArgs e) => SetEpisodesExpanded(!_episodesExpanded);

    void OnToggleCast(object sender, RoutedEventArgs e) => SetCastExpanded(!_castExpanded);

    void SetEpisodesExpanded(bool expand)
    {
        _episodesExpanded = expand;
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut };
        var dur = TimeSpan.FromMilliseconds(240);

        if (expand)
        {
            SeasonsSection.Visibility = Visibility.Visible;
            SeasonsSection.BeginAnimation(MaxHeightProperty, null);
            SeasonsSection.MaxHeight = 0;
            SeasonsSection.UpdateLayout();
            double targetH = Math.Max(260, SeasonsSection.DesiredSize.Height + 24);
            var grow = new System.Windows.Media.Animation.DoubleAnimation(0, targetH, dur) { EasingFunction = ease };
            grow.Completed += (_, _) => { if (_episodesExpanded) { SeasonsSection.BeginAnimation(MaxHeightProperty, null); SeasonsSection.MaxHeight = double.PositiveInfinity; } };
            SeasonsSection.BeginAnimation(MaxHeightProperty, grow);
            SeasonsSection.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            EpisodesDrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-10, 0, dur) { EasingFunction = ease });
            EpisodesChevronRot.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(0, dur) { EasingFunction = ease });
        }
        else
        {
            double curH = SeasonsSection.ActualHeight;
            var shrink = new System.Windows.Media.Animation.DoubleAnimation(curH, 0, dur) { EasingFunction = ease };
            shrink.Completed += (_, _) => { if (!_episodesExpanded) { SeasonsSection.Visibility = Visibility.Collapsed; SeasonsSection.BeginAnimation(MaxHeightProperty, null); SeasonsSection.MaxHeight = double.PositiveInfinity; } };
            SeasonsSection.BeginAnimation(MaxHeightProperty, shrink);
            SeasonsSection.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(SeasonsSection.Opacity, 0, dur) { EasingFunction = ease });
            EpisodesDrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-10, dur) { EasingFunction = ease });
            EpisodesChevronRot.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(-90, dur) { EasingFunction = ease });
        }
    }

    void SetCastExpanded(bool expand)
    {
        _castExpanded = expand;
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut };
        var dur = TimeSpan.FromMilliseconds(240);

        if (expand)
        {
            CastDrawer.Visibility = Visibility.Visible;
            CastDrawer.BeginAnimation(MaxHeightProperty, null);
            CastDrawer.MaxHeight = 0;
            CastDrawer.UpdateLayout();
            double targetH = Math.Max(200, CastDrawer.DesiredSize.Height + 16);
            var grow = new System.Windows.Media.Animation.DoubleAnimation(0, targetH, dur) { EasingFunction = ease };
            grow.Completed += (_, _) => { if (_castExpanded) { CastDrawer.BeginAnimation(MaxHeightProperty, null); CastDrawer.MaxHeight = double.PositiveInfinity; } };
            CastDrawer.BeginAnimation(MaxHeightProperty, grow);
            CastDrawer.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            CastDrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-10, 0, dur) { EasingFunction = ease });
            CastChevronRot.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(0, dur) { EasingFunction = ease });
        }
        else
        {
            double curH = CastDrawer.ActualHeight;
            var shrink = new System.Windows.Media.Animation.DoubleAnimation(curH, 0, dur) { EasingFunction = ease };
            shrink.Completed += (_, _) => { if (!_castExpanded) { CastDrawer.Visibility = Visibility.Collapsed; CastDrawer.BeginAnimation(MaxHeightProperty, null); CastDrawer.MaxHeight = double.PositiveInfinity; } };
            CastDrawer.BeginAnimation(MaxHeightProperty, shrink);
            CastDrawer.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(CastDrawer.Opacity, 0, dur) { EasingFunction = ease });
            CastDrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-10, dur) { EasingFunction = ease });
            CastChevronRot.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(-90, dur) { EasingFunction = ease });
        }
    }

    void OnCastWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (sender is DependencyObject d && FindDescendant<ScrollViewer>(d) is { } sv && sv.ScrollableWidth > 0)
        {
            SmoothScroll.By(sv, -e.Delta, horizontal: true);
            e.Handled = true;
        }
    }

    static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    async Task PopulateSeasonsAsync(CatalogDetail detail, CancellationToken ct)
    {
        _episodesExpanded = false;
        SeasonsSection.Visibility = Visibility.Collapsed;
        SeasonsSection.Opacity = 0;
        EpisodesDrawerShift.Y = -10;
        EpisodesChevronRot.Angle = -90;

        if (!detail.Item.IsShow || detail.Seasons.Count == 0)
        {
            EpisodesToggleBtn.Visibility = Visibility.Collapsed;
            return;
        }

        EpisodesToggleLabel.Text = $"Episodes ({detail.Seasons.Count} {(detail.Seasons.Count == 1 ? "season" : "seasons")})";
        EpisodesToggleBtn.Visibility = Visibility.Visible;
        SeasonTabs.Children.Clear();
        RadioButton? firstBtn = null;
        foreach (var s in detail.Seasons)
        {
            var rb = new RadioButton
            {
                Content = s.EpisodeCount > 0 ? $"{s.Name} ({s.EpisodeCount})" : s.Name,
                GroupName = "discSeasons",
                Margin = new Thickness(0, 0, 8, 8),
                Tag = s.SeasonNumber,
                Style = TryFindResource("Lumina.Seg.Item") as Style,
            };
            rb.Click += async (_, _) => await LoadSeasonAsync(detail, s.SeasonNumber);
            SeasonTabs.Children.Add(rb);
            firstBtn ??= rb;
        }

        if (firstBtn != null)
        {
            firstBtn.IsChecked = true;
            await LoadSeasonAsync(detail, (int)firstBtn.Tag);
        }
    }

    async Task LoadSeasonAsync(CatalogDetail detail, int seasonNumber)
    {
        try { _epCts?.Cancel(); } catch { }
        _epCts?.Dispose();
        _epCts = new CancellationTokenSource();
        var ct = _epCts.Token;

        SeasonLoading.Visibility = Visibility.Visible;
        EpisodesList.ItemsSource = null;
        try
        {
            var eps = await CatalogService.LoadSeasonEpisodesAsync(detail, seasonNumber, ct);
            if (ct.IsCancellationRequested) return;
            SeasonLoading.Visibility = Visibility.Collapsed;
            EpisodesList.ItemsSource = eps;
            PrefetchEpisodeStills(eps, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch
        {
            if (ct.IsCancellationRequested) return;
            SeasonLoading.Visibility = Visibility.Collapsed;
        }
    }

    void PrefetchEpisodeStills(IReadOnlyList<CatalogEpisode> eps, CancellationToken ct)
    {
        var pending = new List<CatalogEpisode>();
        foreach (var ep in eps)
        {
            if (string.IsNullOrWhiteSpace(ep.StillUrl)) continue;
            var hit = DiscoverImageCache.Default.TryGetExisting(ep.StillUrl);
            if (hit != null) ep.LocalStillPath = hit;
            else pending.Add(ep);
        }
        if (pending.Count == 0) return;

        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(3, 3);
            await Task.WhenAll(pending.Select(async ep =>
            {
                try
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var path = await DiscoverImageCache.Default.GetOrDownloadAsync(ep.StillUrl, ct).ConfigureAwait(false);
                        if (path != null && !ct.IsCancellationRequested)
                            _ = Dispatcher.BeginInvoke(() => ep.LocalStillPath = path, DispatcherPriority.Background);
                    }
                    finally { gate.Release(); }
                }
                catch (OperationCanceledException) { }
            })).ConfigureAwait(false);
        }, ct);
    }

    void InfoColumnFade(double to, bool animate = false)
    {
        if (FindName("MetaLineHost") is FrameworkElement meta && meta.Parent is FrameworkElement infoCol)
        {
            if (!animate || !SystemParameters.ClientAreaAnimation)
            {
                infoCol.BeginAnimation(OpacityProperty, null);
                infoCol.Opacity = to;
            }
            else
            {
                infoCol.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(infoCol.Opacity, to, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
                });
            }
        }
    }

    void LoadImageInto(Image target, string? url, int decodeWidth, Action? onLoaded = null, Action? onFailed = null, bool clearPrevious = true)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            if (clearPrevious) { target.Source = null; target.Tag = null; }
            onFailed?.Invoke();
            return;
        }
        // If this exact URL is already shown, do nothing (zero flicker!).
        if (target.Source != null && string.Equals(target.Tag as string, url, StringComparison.Ordinal))
        {
            onLoaded?.Invoke();
            return;
        }
        if (clearPrevious)
        {
            target.Source = null;
            target.Tag = null;
        }
        var existing = DiscoverImageCache.Default.TryGetExisting(url);
        if (existing != null)
        {
            ApplyBitmap(target, existing, decodeWidth, onLoaded, onFailed);
            target.Tag = url;
            return;
        }
        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            var path = await DiscoverImageCache.Default.GetOrDownloadAsync(url, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            if (path != null)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    ApplyBitmap(target, path, decodeWidth, onLoaded, onFailed);
                    target.Tag = url;
                }, DispatcherPriority.Background);
            }
            else if (onFailed != null)
            {
                _ = Dispatcher.BeginInvoke(onFailed, DispatcherPriority.Background);
            }
        }, ct);
    }

    static void ApplyBitmap(Image target, string path, int maxWidth, Action? onLoaded, Action? onFailed = null)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) { onFailed?.Invoke(); return; }

            int srcWidth = 0;
            if (maxWidth > 0)
            {
                try
                {
                    using var headerMs = new MemoryStream(bytes, writable: false);
                    var decoder = BitmapDecoder.Create(headerMs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0) srcWidth = decoder.Frames[0].PixelWidth;
                }
                catch { }
            }

            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            if (maxWidth > 0 && srcWidth > maxWidth) img.DecodePixelWidth = maxWidth;
            using var ms = new MemoryStream(bytes, writable: false);
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();

            target.Source = NormalizeDpiIfNeeded(img);
            onLoaded?.Invoke();
        }
        catch { onFailed?.Invoke(); }
    }

    /// <summary>
    /// Some TMDB PNG logos have mismatched DpiX/DpiY metadata (pHYs chunk). Browsers ignore it,
    /// while WPF stretches the logo. Re-wrap with square 96x96 DPI when needed.
    /// </summary>
    public static BitmapSource NormalizeDpiIfNeeded(BitmapSource source)
    {
        if (Math.Abs(source.DpiX - source.DpiY) <= 0.5) return source;
        try
        {
            int w = source.PixelWidth;
            int h = source.PixelHeight;
            int stride = (w * source.Format.BitsPerPixel + 7) / 8;
            var pixels = new byte[h * stride];
            source.CopyPixels(pixels, stride, 0);
            var fixedImg = BitmapSource.Create(w, h, 96, 96, source.Format, source.Palette, pixels, stride);
            fixedImg.Freeze();
            return fixedImg;
        }
        catch { return source; }
    }

    void OnBackClick(object sender, RoutedEventArgs e)
    {
        CancelAll();
        BackRequested?.Invoke();
    }

    async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_seedItem != null) await ShowAsync(_seedItem);
    }

    void OnPlayLocalClick(object sender, RoutedEventArgs e)
    {
        if (_localMatch != null) PlayFromLibraryRequested?.Invoke(_localMatch);
    }

    /// <summary>Invoked by the "show trailer" voice command when DiscoverDetailsView is open.</summary>
    public bool TriggerTrailerFromVoice()
    {
        if (_trailerLoading) return true;
        if (_detail?.TrailerKey is { Length: > 0 } key)
        {
            SetTrailerLoading(true);
            TrailerRequested?.Invoke(_detail.Item.Title, key);
            return true;
        }
        return false;
    }

    void OnTrailerClick(object sender, RoutedEventArgs e)
    {
        if (_trailerLoading)
        {
            SetTrailerLoading(false);
            TrailerCancelRequested?.Invoke();
            return;
        }
        if (_detail?.TrailerKey is { Length: > 0 } key)
        {
            SetTrailerLoading(true);
            TrailerRequested?.Invoke(_detail.Item.Title, key);
        }
    }
}
