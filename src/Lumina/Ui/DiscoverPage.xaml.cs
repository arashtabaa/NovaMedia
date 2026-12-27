using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Lumina.Discover;

namespace Lumina;

public partial class DiscoverPage : UserControl
{
    public event Action<CatalogItem>? ItemInvoked;
    public event Action? OpenSettingsRequested;
    public event Action? HeaderFocusRequested;
    public event Action? ClearHeaderSearchRequested;

    readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer _prefetchTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    CatalogItem? _prefetchCandidate;
    CancellationTokenSource? _loadCts;
    CancellationTokenSource? _imageCts;

    CatalogHome? _home;
    CatalogSource _activeSource = CatalogSource.Tmdb;
    FallbackReason _activeFallback = FallbackReason.None;
    bool _bannerDismissed;
    bool _suppressGenreChange;
    bool _loadedOnce;
    bool _focusFirstAfterLoad;
    bool _pendingGenreApply;
    string? _lastOpenedKey;
    string? _lastOpenedRowKey;
    int _lastOpenedIndex = -1;
    bool _lastOpenedWasGrid;
    double _lastOpenedScroll;

    string _searchQuery = "";
    string _kindFilter = "all"; // all | movie | show
    CatalogGenre? _selectedGenre;
    string? _activeRowKey;
    string? _activeRowKind;
    string? _activeRowTitle;
    double _homeScrollBeforeRow;
    string? _homeRowKeyBeforeRow;
    int _currentPage = 1;
    bool _hasMore;
    bool _lastLoadWasAppend;
    int _renderVersion;
    CatalogSource? _gridSource;

    readonly ObservableCollection<CatalogItem> _gridItems = new();

    sealed record GenreChoice(string Label, CatalogGenre? Genre)
    {
        public override string ToString() => Label;
    }

    public DiscoverPage()
    {
        InitializeComponent();
        ResultsList.ItemsSource = _gridItems;
        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await ExecuteGridQueryAsync(reset: true, focusFirst: false);
        };
        _prefetchTimer.Tick += (_, _) =>
        {
            _prefetchTimer.Stop();
            if (_prefetchCandidate is { } item) DiscoverDetailsView.PrefetchItem(item);
        };
    }

    void SchedulePrefetch(CatalogItem? item)
    {
        if (item == null) return;
        _prefetchCandidate = item;
        _prefetchTimer.Stop();
        _prefetchTimer.Start();
    }

    public ScrollViewer ScrollHost => Scroller;
    public bool IsGenreDropDownOpen => GenreBox.IsDropDownOpen;

    /// <summary>Returns the currently focused or selected CatalogItem poster (for voice commands like "show trailer").</summary>
    public CatalogItem? GetFocusedItem()
    {
        if (Keyboard.FocusedElement is ListBoxItem { DataContext: CatalogItem focused })
            return focused;
        if (GridHost.Visibility == Visibility.Visible && ResultsList.SelectedItem is CatalogItem gridItem)
            return gridItem;
        if (ShelvesHost.Visibility == Visibility.Visible)
        {
            foreach (var shelf in ShelvesHost.Children.OfType<Shelf>().Where(s => s.IsVisible))
            {
                if (shelf.IsKeyboardFocusWithin && shelf.List.SelectedItem is CatalogItem shelfItem)
                    return shelfItem;
            }
        }
        return null;
    }

    public bool HasResults =>
        (GridHost.Visibility == Visibility.Visible && _gridItems.Count > 0) ||
        (ShelvesHost.Visibility == Visibility.Visible && ShelvesHost.Children.OfType<Shelf>().Any(s => s.IsVisible && s.List.Items.Count > 0));

    public bool IsInRowView => _activeRowKey != null;

    /// <summary>Opens the main Discover home shelves (resets any ALL row, search, or genre filter and scrolls to top).</summary>
    public async Task OpenHomeAsync(bool focusFirst = false)
    {
        bool hadState = IsGridMode || _kindFilter != "all";
        if (hadState)
        {
            _suppressGenreChange = true;
            try
            {
                _searchQuery = "";
                _selectedGenre = null;
                _activeRowKey = null;
                _activeRowKind = null;
                _activeRowTitle = null;
                _gridSource = null;
                _lastLoadWasAppend = false;
                _kindFilter = "all";
                KindAll.IsChecked = true;
                if (GenreBox.Items.Count > 0) GenreBox.SelectedIndex = 0;
            }
            finally { _suppressGenreChange = false; }
            _searchTimer.Stop();
            ClearHeaderSearchRequested?.Invoke();
        }

        if (!_loadedOnce || _home == null)
        {
            _focusFirstAfterLoad = focusFirst;
            await LoadHomeAsync();
            return;
        }

        if (hadState || ShelvesHost.Visibility != Visibility.Visible || ShelvesHost.Children.Count == 0)
        {
            RenderShelves(_home);
            ShowState(shelves: true);
        }
        SmoothScroll.SnapTo(Scroller, 0);
        if (focusFirst)
            _ = Dispatcher.BeginInvoke(() => FocusFirstPoster(), DispatcherPriority.Loaded);
    }

    /// <summary>Returns from a shelf's ALL grid view back to the Discover home shelves, restoring scroll position.</summary>
    public Task ReturnFromRowViewAsync(bool focusBack = false)
    {
        _activeRowKey = null;
        _activeRowKind = null;
        _activeRowTitle = null;
        _gridSource = null;
        _lastLoadWasAppend = false;
        _searchTimer.Stop();

        if (_home == null)
        {
            _focusFirstAfterLoad = focusBack;
            return LoadHomeAsync();
        }

        // Reuse the existing ShelvesHost so horizontal scroll offsets (already sitting on ALL) are preserved with zero jump!
        if (ShelvesHost.Children.Count == 0)
            RenderShelves(_home, immediateAll: _homeScrollBeforeRow > 4);
        ShowState(shelves: true);
        UpdateLayout();
        SmoothScroll.SnapTo(Scroller, _homeScrollBeforeRow);
        if (focusBack)
        {
            var rowKey = _homeRowKeyBeforeRow;
            var shelf = rowKey == null
                ? null
                : ShelvesHost.Children.OfType<Shelf>().FirstOrDefault(s => s.IsVisible && string.Equals(s.Tag as string, rowKey, StringComparison.Ordinal));
            if (shelf != null && shelf.List.Items.Count > 0)
                FocusListItem(shelf.List, shelf.List.Items.Count - 1, scroll: false);
            else
                FocusFirstPoster();
        }
        return Task.CompletedTask;
    }

    /// <summary>Ensures Discover has loaded fresh content when navigated to.</summary>
    public async Task ActivateAsync(bool focusFirst = false)
    {
        var (expected, _, _) = CatalogService.GetCurrentSourceState();
        bool sourceChanged = _loadedOnce && expected != _activeSource && _activeFallback != FallbackReason.None;
        if (!_loadedOnce || sourceChanged || (_home == null && ErrorView.Visibility != Visibility.Visible))
        {
            _focusFirstAfterLoad = focusFirst;
            await LoadHomeAsync();
        }
        else if (focusFirst)
        {
            FocusFirstPoster();
        }
    }

    /// <summary>Called from the main header SearchBox when Discover is active.</summary>
    public void SetSearchQuery(string query, bool immediate = false, bool focusFirstOnComplete = false)
    {
        _searchQuery = (query ?? "").Trim();
        _activeRowKey = null;
        if (_searchQuery.Length > 0) _selectedGenre = null;
        _focusFirstAfterLoad = focusFirstOnComplete;
        _searchTimer.Stop();
        if (immediate)
        {
            _ = ExecuteGridQueryAsync(reset: true, focusFirst: focusFirstOnComplete);
        }
        else
        {
            _searchTimer.Start();
        }
    }

    public void ClearSearchStateQuietly()
    {
        _searchTimer.Stop();
        _searchQuery = "";
    }

    /// <summary>Cancels any in-flight search or page requests when leaving Discover.</summary>
    public void Deactivate()
    {
        _searchTimer.Stop();
        _prefetchTimer.Stop();
        CancelLoads();
    }

    public void FocusInitial()
    {
        if (!FocusCurrentOrFirstPoster())
            KindAll.Focus();
    }

    void RememberOpenedItem(CatalogItem item, string? rowKey, int index, bool isGrid)
    {
        _lastOpenedKey = item.Key;
        _lastOpenedRowKey = rowKey;
        _lastOpenedIndex = index;
        _lastOpenedWasGrid = isGrid;
        _lastOpenedScroll = Scroller.VerticalOffset;
    }

    /// <summary>Restores exact scroll position, row, and keyboard focus to the exact poster the user opened before entering DiscoverDetails.</summary>
    public bool RestoreLastOpenedFocus()
    {
        UpdateLayout();
        if (_lastOpenedKey == null) return FocusFirstPoster();

        SmoothScroll.SnapTo(Scroller, _lastOpenedScroll);

        if (_lastOpenedWasGrid && GridHost.Visibility == Visibility.Visible)
        {
            if (_lastOpenedIndex >= 0 && _lastOpenedIndex < ResultsList.Items.Count &&
                ResultsList.Items[_lastOpenedIndex] is CatalogItem direct && direct.Key == _lastOpenedKey)
                return FocusListItem(ResultsList, _lastOpenedIndex, scroll: false);

            for (int i = 0; i < ResultsList.Items.Count; i++)
            {
                if (ResultsList.Items[i] is CatalogItem ci && ci.Key == _lastOpenedKey)
                    return FocusListItem(ResultsList, i, scroll: false);
            }
            return FocusFirstPoster();
        }

        if (!_lastOpenedWasGrid && ShelvesHost.Visibility == Visibility.Visible)
        {
            // Match the exact originating shelf first so duplicate titles in multiple rows never jump to the wrong row.
            var targetShelf = ShelvesHost.Children.OfType<Shelf>()
                .FirstOrDefault(s => s.IsVisible && string.Equals(s.Tag as string, _lastOpenedRowKey, StringComparison.Ordinal));
            if (targetShelf != null)
            {
                if (_lastOpenedIndex >= 0 && _lastOpenedIndex < targetShelf.List.Items.Count &&
                    targetShelf.List.Items[_lastOpenedIndex] is CatalogItem direct && direct.Key == _lastOpenedKey)
                    return FocusListItem(targetShelf.List, _lastOpenedIndex, scroll: false);

                for (int i = 0; i < targetShelf.List.Items.Count; i++)
                {
                    if (targetShelf.List.Items[i] is CatalogItem ci && ci.Key == _lastOpenedKey)
                        return FocusListItem(targetShelf.List, i, scroll: false);
                }
            }
        }

        return FocusFirstPoster();
    }

    /// <summary>Returns focus to the previously selected poster in the first visible shelf (or results grid), falling back to index 0.</summary>
    bool FocusCurrentOrFirstPoster()
    {
        UpdateLayout();
        if (GridHost.Visibility == Visibility.Visible && _gridItems.Count > 0)
        {
            int idx = ResultsList.SelectedIndex >= 0 ? ResultsList.SelectedIndex : 0;
            return FocusListItem(ResultsList, idx);
        }
        if (ShelvesHost.Visibility == Visibility.Visible)
        {
            var firstShelf = ShelvesHost.Children.OfType<Shelf>().FirstOrDefault(s => s.IsVisible && s.List.Items.Count > 0);
            if (firstShelf != null)
            {
                int idx = firstShelf.List.SelectedIndex >= 0 ? firstShelf.List.SelectedIndex : 0;
                return FocusListItem(firstShelf.List, idx);
            }
        }
        return false;
    }

    /// <summary>Focuses the first visible poster card (either in the first shelf or in the results grid).</summary>
    public bool FocusFirstPoster()
    {
        UpdateLayout();
        if (GridHost.Visibility == Visibility.Visible && _gridItems.Count > 0)
        {
            return FocusListItem(ResultsList, 0);
        }
        if (ShelvesHost.Visibility == Visibility.Visible)
        {
            var firstShelf = ShelvesHost.Children.OfType<Shelf>().FirstOrDefault(s => s.IsVisible && s.List.Items.Count > 0);
            if (firstShelf != null) return FocusListItem(firstShelf.List, 0);
        }
        return false;
    }

    public bool HandleArrowNavigation(Key key, UIElement focused)
    {
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right)) return false;

        // If the GenreBox dropdown is open, let the ComboBox handle Up/Down/Enter/Escape itself.
        if (GenreBox.IsDropDownOpen) return false;

        // 1. Inside the FilterBar (All / Movies / TV shows / GenreBox / ClearFiltersBtn)
        if (FilterBar.IsKeyboardFocusWithin)
        {
            var list = new List<FrameworkElement> { KindAll, KindMovies, KindShows, GenreBox };
            if (ClearFiltersBtn.IsEnabled && ClearFiltersBtn.Visibility == Visibility.Visible) list.Add(ClearFiltersBtn);
            var controls = list.ToArray();
            int idx = Array.FindIndex(controls, c => ReferenceEquals(c, focused) || c.IsKeyboardFocusWithin);
            if (idx < 0) idx = 0;

            if (key == Key.Right)
            {
                controls[Math.Min(idx + 1, controls.Length - 1)].Focus();
                return true;
            }
            if (key == Key.Left)
            {
                if (idx == 0 && GridBackBtn.Visibility == Visibility.Visible)
                {
                    GridBackBtn.Focus();
                    return true;
                }
                controls[Math.Max(idx - 1, 0)].Focus();
                return true;
            }
            if (key == Key.Down)
            {
                if (FocusCurrentOrFirstPoster()) return true;
                return false;
            }
            if (key == Key.Up)
            {
                HeaderFocusRequested?.Invoke();
                SmoothScroll.To(Scroller, 0, horizontal: false, speed: 13.0);
                return true;
            }
            return false;
        }

        // 2. Inside ShelvesHost: Up/Down jumps between poster rows, Up from row 0 goes to FilterBar.
        if (ShelvesHost.Visibility == Visibility.Visible && FindAncestor<Shelf>(focused) is { } shelf)
        {
            var shelves = ShelvesHost.Children.OfType<Shelf>().Where(s => s.IsVisible && s.List.Items.Count > 0).ToList();
            int idx = shelves.IndexOf(shelf);
            if (idx >= 0 && key is Key.Up or Key.Down)
            {
                int nextIdx = idx + (key == Key.Down ? 1 : -1);
                if (nextIdx >= 0 && nextIdx < shelves.Count)
                {
                    FocusListItem(shelves[nextIdx].List, shelves[nextIdx].List.SelectedIndex >= 0 ? shelves[nextIdx].List.SelectedIndex : 0);
                }
                else if (key == Key.Up)
                {
                    FocusFilterBar();
                }
                return true;
            }
            if (key == Key.Left && shelf.List.SelectedIndex <= 0)
            {
                return true;
            }
            return false;
        }

        // 3. Inside ResultsList grid: Up from the first row goes to FilterBar; Down from the last row goes to LoadMoreBtn.
        if (GridHost.Visibility == Visibility.Visible && (ReferenceEquals(focused, ResultsList) || ResultsList.IsKeyboardFocusWithin))
        {
            if (key is Key.Up or Key.Down && ResultsList.SelectedItem is { } cur)
            {
                int curIdx = ResultsList.Items.IndexOf(cur);
                if (curIdx >= 0 && ResultsList.ItemContainerGenerator.ContainerFromIndex(curIdx) is FrameworkElement curEl)
                {
                    var curPos = curEl.TranslatePoint(new Point(0, 0), ResultsList);
                    int targetIdx = FindVerticalNeighbor(curIdx, curPos, key == Key.Down);
                    if (targetIdx >= 0)
                    {
                        FocusListItem(ResultsList, targetIdx);
                        return true;
                    }
                    if (key == Key.Up)
                    {
                        FocusFilterBar();
                        return true;
                    }
                    if (key == Key.Down && LoadMoreBtn.IsVisible)
                    {
                        LoadMoreBtn.Focus();
                        return true;
                    }
                }
            }
            return false;
        }

        if (ReferenceEquals(focused, LoadMoreBtn) && key == Key.Up && _gridItems.Count > 0)
        {
            FocusListItem(ResultsList, _gridItems.Count - 1);
            return true;
        }

        return false;
    }

    int FindVerticalNeighbor(int curIdx, Point curPos, bool down)
    {
        int best = -1;
        double bestDy = double.MaxValue;
        double bestDx = double.MaxValue;

        for (int i = 0; i < ResultsList.Items.Count; i++)
        {
            if (i == curIdx) continue;
            if (ResultsList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement el) continue;
            var pos = el.TranslatePoint(new Point(0, 0), ResultsList);
            double dy = pos.Y - curPos.Y;
            if (down ? dy <= 20 : dy >= -20) continue;
            double absDy = Math.Abs(dy);
            double absDx = Math.Abs(pos.X - curPos.X);
            if (absDy < bestDy - 10 || (Math.Abs(absDy - bestDy) <= 10 && absDx < bestDx))
            {
                bestDy = absDy;
                bestDx = absDx;
                best = i;
            }
        }
        return best;
    }

    void FocusFilterBar()
    {
        SmoothScroll.To(Scroller, 0, horizontal: false, speed: 13.0);
        var active = _kindFilter switch { CatalogKind.Movie => KindMovies, CatalogKind.Show => KindShows, _ => KindAll };
        active.Focus();
    }

    bool FocusListItem(ListBox list, int index, bool scroll = true)
    {
        if (list.Items.Count == 0) return false;
        index = Math.Clamp(index, 0, list.Items.Count - 1);
        list.SelectedIndex = index;
        if (list.SelectedItem is CatalogItem focusedItem) SchedulePrefetch(focusedItem);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem lbi)
        {
            lbi.IsSelected = true;
            lbi.Focus();
            Keyboard.Focus(lbi);
            if (scroll) ScrollElementIntoView(lbi);
            return true;
        }
        list.ScrollIntoView(list.Items[index]);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem lbi2)
        {
            lbi2.IsSelected = true;
            lbi2.Focus();
            Keyboard.Focus(lbi2);
            if (scroll) ScrollElementIntoView(lbi2);
            return true;
        }
        return false;
    }

    /// <summary>Smoothly scrolls DiscoverPage.Scroller using the exact same formula as LibraryPage in MainWindow.</summary>
    void ScrollElementIntoView(FrameworkElement fe)
    {
        if (Scroller.ScrollableHeight <= 0) return;
        const double padTop = 22;
        const double padBottom = 24;
        const double vSpeed = 16.0;
        try
        {
            double curY = Scroller.VerticalOffset;
            double tgtY = SmoothScroll.TargetOffset(Scroller, horizontal: false);
            double remY = tgtY - curY;
            var cardTop = fe.TranslatePoint(new Point(0, 0), Scroller).Y - padTop - remY;
            var cardBottom = fe.TranslatePoint(new Point(0, fe.ActualHeight), Scroller).Y + padBottom - remY;

            // Keep the shelf heading visible when moving to a shelf row, matching HomePage in MainWindow.
            if (FindAncestor<Shelf>(fe) is { } shelf)
            {
                var shelfTop = shelf.TranslatePoint(new Point(0, 0), Scroller).Y - 12 - remY;
                if (cardBottom - shelfTop <= Scroller.ViewportHeight)
                    cardTop = Math.Min(cardTop, shelfTop);
            }

            if (cardBottom > Scroller.ViewportHeight)
                SmoothScroll.To(Scroller, tgtY + (cardBottom - Scroller.ViewportHeight), horizontal: false, speed: vSpeed);
            else if (cardTop < 0)
                SmoothScroll.To(Scroller, tgtY + cardTop, horizontal: false, speed: vSpeed);
        }
        catch { fe.BringIntoView(); }
    }

    static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T match) return match;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    void CancelLoads()
    {
        try { _loadCts?.Cancel(); } catch { }
        _loadCts?.Dispose();
        _loadCts = null;
        try { _imageCts?.Cancel(); } catch { }
        _imageCts?.Dispose();
        _imageCts = null;
    }

    CancellationToken BeginLoad()
    {
        try { _loadCts?.Cancel(); } catch { }
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        return _loadCts.Token;
    }

    CancellationToken BeginImageBatch()
    {
        try { _imageCts?.Cancel(); } catch { }
        _imageCts?.Dispose();
        _imageCts = new CancellationTokenSource();
        return _imageCts.Token;
    }

    bool IsGridMode =>
        !string.IsNullOrWhiteSpace(_searchQuery) || _selectedGenre != null || _activeRowKey != null;

    async Task LoadHomeAsync()
    {
        var ct = BeginLoad();
        bool warmHit = CatalogService.TryGetCachedHome(out var warmHome);
        if (!warmHit) ShowState(loading: true);
        try
        {
            var home = warmHit ? warmHome : await CatalogService.LoadHomeAsync(ct);
            if (ct.IsCancellationRequested) return;
            _home = home;
            _loadedOnce = true;
            _activeSource = home.Source;
            _activeFallback = home.FallbackReason;
            UpdateSourceUi(home.Source, home.FallbackReason);
            PopulateGenres(home);
            RenderShelves(home);
            ShowState(shelves: true);
            PrefetchImages(home.Rows, prioritizeTopRows: true);
            if (_focusFirstAfterLoad)
            {
                _focusFirstAfterLoad = false;
                _ = Dispatcher.BeginInvoke(() => FocusFirstPoster(), DispatcherPriority.Loaded);
            }
            if (warmHit)
            {
                // Refresh InLibrary badges quietly off the UI thread without delaying page open.
                _ = CatalogService.RefreshInLibraryAsync(home.Rows.SelectMany(r => r.Items), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ShowError(DescribeError(ex));
        }
    }

    void RenderShelves(CatalogHome home, bool immediateAll = false)
    {
        int version = ++_renderVersion;
        ShelvesHost.Children.Clear();
        var template = TryFindResource("Lumina.DiscoverPosterCard") as DataTemplate;
        var rows = home.Rows.Where(r => _kindFilter == "all" || r.Kind == _kindFilter).ToList();
        int immediateRows = immediateAll ? rows.Count : 3;

        Shelf BuildShelf(CatalogRow row)
        {
            var shelf = new Shelf
            {
                Title = row.Title,
                Tag = row.RowKey,
                ShowSeeAll = true,
                CardTemplate = template,
                Margin = new Thickness(0, 0, 0, 26),
            };
            shelf.SetItems(row.Items);
            var captured = row;
            shelf.ItemInvoked += obj =>
            {
                if (obj is CatalogItem item)
                {
                    int idx = shelf.List.Items.IndexOf(item);
                    RememberOpenedItem(item, captured.RowKey, idx, isGrid: false);
                    ItemInvoked?.Invoke(item);
                }
            };
            shelf.SeeAllClicked += async () =>
            {
                _homeScrollBeforeRow = Scroller.VerticalOffset;
                _homeRowKeyBeforeRow = captured.RowKey;
                _selectedGenre = null;
                _activeRowKey = captured.RowKey;
                _activeRowKind = captured.Kind;
                _activeRowTitle = captured.Title;
                _gridSource = captured.Source;
                await ExecuteGridQueryAsync(reset: true, focusFirst: true);
            };
            return shelf;
        }

        // Render the 3 visible rows immediately so the first frame paints right away;
        // append off-screen rows one per Background tick (ListBox uses a non-virtualized StackPanel).
        for (int i = 0; i < Math.Min(immediateRows, rows.Count); i++)
            ShelvesHost.Children.Add(BuildShelf(rows[i]));

        if (rows.Count > immediateRows)
        {
            void AppendRemaining(int nextIndex)
            {
                if (version != _renderVersion || nextIndex >= rows.Count) return;
                ShelvesHost.Children.Add(BuildShelf(rows[nextIndex]));
                if (nextIndex + 1 < rows.Count)
                    _ = Dispatcher.BeginInvoke(() => AppendRemaining(nextIndex + 1), DispatcherPriority.Background);
            }
            _ = Dispatcher.BeginInvoke(() => AppendRemaining(immediateRows), DispatcherPriority.Background);
        }
    }

    void PopulateGenres(CatalogHome home)
    {
        _suppressGenreChange = true;
        try
        {
            var currentName = _selectedGenre?.Name;
            var currentSource = _selectedGenre?.Source;
            var list = new List<GenreChoice> { new("All genres", null) };
            IEnumerable<CatalogGenre> sourceGenres = _kindFilter switch
            {
                CatalogKind.Movie => home.MovieGenres,
                CatalogKind.Show => home.ShowGenres,
                _ => home.MovieGenres.Concat(home.ShowGenres.Where(s => !home.MovieGenres.Any(m => string.Equals(m.Name, s.Name, StringComparison.OrdinalIgnoreCase)))),
            };
            foreach (var g in sourceGenres) list.Add(new GenreChoice(g.Name, g));
            GenreBox.ItemsSource = list;
            int idx = currentName == null ? 0 : list.FindIndex(c => c.Genre != null && c.Genre.Source == currentSource && string.Equals(c.Genre.Name, currentName, StringComparison.OrdinalIgnoreCase));
            GenreBox.SelectedIndex = Math.Max(0, idx);
        }
        finally
        {
            _suppressGenreChange = false;
        }
    }

    void UpdateSourceUi(CatalogSource source, FallbackReason reason)
    {
        // Only show the non-intrusive notice when Cinemeta fallback is active (no TMDB pill badge in TMDB mode).
        if (source == CatalogSource.Cinemeta && !_bannerDismissed)
        {
            FallbackBannerText.Text = CatalogService.FallbackMessage(reason);
            RetryTmdbBtn.Visibility = reason is not FallbackReason.NoApiKey and not FallbackReason.None
                ? Visibility.Visible
                : Visibility.Collapsed;
            FallbackBanner.Visibility = Visibility.Visible;
        }
        else
        {
            FallbackBanner.Visibility = Visibility.Collapsed;
        }
    }

    async Task ExecuteGridQueryAsync(bool reset, bool focusFirst)
    {
        if (!IsGridMode)
        {
            if (_home != null)
            {
                RenderShelves(_home);
                ShowState(shelves: true);
                if (focusFirst) _ = Dispatcher.BeginInvoke(() => FocusFirstPoster(), DispatcherPriority.Loaded);
            }
            else
            {
                _focusFirstAfterLoad = focusFirst;
                await LoadHomeAsync();
            }
            return;
        }

        var ct = BeginLoad();
        int targetPage = reset ? 1 : _currentPage + 1;
        _lastLoadWasAppend = !reset;
        if (reset)
        {
            _currentPage = 1;
            _gridItems.Clear();
            ShowState(loading: true);
            GridTitle.Visibility = Visibility.Visible;
            SetClearFiltersVisible(true);
        }
        else
        {
            LoadMoreBtn.IsEnabled = false;
        }

        try
        {
            CatalogPage page;
            var query = _searchQuery;
            if (!string.IsNullOrEmpty(query))
            {
                var kind = _kindFilter == "all" ? null : _kindFilter;
                page = await CatalogService.SearchAsync(query, kind, targetPage, reset ? null : _gridSource, ct);
                _gridSource = page.Source;
                GridTitle.Text = $"Results for \"{query}\"";
            }
            else if (_selectedGenre != null)
            {
                if (_kindFilter == "all" && _home != null)
                {
                    var movieGenre = MapGenreToKind(_selectedGenre, CatalogKind.Movie, _home);
                    var showGenre = MapGenreToKind(_selectedGenre, CatalogKind.Show, _home);
                    if (movieGenre != null && showGenre != null)
                    {
                        var mt = CatalogService.BrowseGenreAsync(movieGenre, targetPage, ct);
                        var st = CatalogService.BrowseGenreAsync(showGenre, targetPage, ct);
                        await Task.WhenAll(mt, st);
                        var merged = InterleaveItems(mt.Result.Items, st.Result.Items);
                        page = new CatalogPage(merged, targetPage, mt.Result.HasMore || st.Result.HasMore, mt.Result.Source, mt.Result.FallbackReason);
                        _gridSource = page.Source;
                        GridTitle.Text = $"{_selectedGenre.Name} · Movies & TV shows";
                    }
                    else
                    {
                        var single = movieGenre ?? showGenre ?? _selectedGenre;
                        page = await CatalogService.BrowseGenreAsync(single, targetPage, ct);
                        _gridSource = page.Source;
                        GridTitle.Text = $"{single.Name} · {CatalogKind.Display(single.Kind)}s";
                    }
                }
                else
                {
                    page = await CatalogService.BrowseGenreAsync(_selectedGenre, targetPage, ct);
                    _gridSource = page.Source;
                    GridTitle.Text = $"{_selectedGenre.Name} · {CatalogKind.Display(_selectedGenre.Kind)}s";
                }
            }
            else
            {
                page = await CatalogService.BrowseRowAsync(_activeRowKey!, _activeRowKind ?? CatalogKind.Movie, _gridSource ?? _activeSource, targetPage, ct);
                GridTitle.Text = _activeRowTitle ?? "Browse";
            }

            if (ct.IsCancellationRequested) return;
            _currentPage = targetPage;
            _activeSource = page.Source;
            _activeFallback = page.FallbackReason;
            UpdateSourceUi(page.Source, page.FallbackReason);

            int firstNewIndex = _gridItems.Count;
            foreach (var item in page.Items)
            {
                if (!_gridItems.Any(x => x.Key == item.Key)) _gridItems.Add(item);
            }
            _hasMore = page.HasMore;
            LoadMoreBtn.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
            LoadMoreBtn.IsEnabled = true;

            if (_gridItems.Count == 0)
            {
                EmptyText.Text = string.IsNullOrWhiteSpace(query)
                    ? "No titles found for this filter."
                    : $"No titles matched \"{query}\".";
                ShowState(empty: true);
            }
            else
            {
                ShowState(grid: true);
                PrefetchImages(page.Items);
                if (focusFirst)
                {
                    int idxToFocus = reset ? 0 : Math.Min(firstNewIndex, _gridItems.Count - 1);
                    _ = Dispatcher.BeginInvoke(() => FocusListItem(ResultsList, idxToFocus), DispatcherPriority.Loaded);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            LoadMoreBtn.IsEnabled = true;
            ShowError(DescribeError(ex));
        }
    }

    void PrefetchImages(IEnumerable<CatalogRow> rows, bool prioritizeTopRows)
    {
        var rowList = rows.ToList();
        if (rowList.Count == 0) return;

        List<CatalogItem> priority;
        List<CatalogItem> rest;
        if (prioritizeTopRows)
        {
            // First 8 posters of the first 3 visible rows first (already warmed during intro => instant cache hits).
            // Track by reference identity (NOT Key) because the same title in another row is a separate CatalogItem instance.
            priority = rowList.Take(3).SelectMany(r => r.Items.Take(8)).ToList();
            var priRefs = new HashSet<CatalogItem>(priority, ReferenceEqualityComparer.Instance);
            rest = rowList.SelectMany(r => r.Items).Where(i => !priRefs.Contains(i)).ToList();
        }
        else
        {
            priority = rowList.SelectMany(r => r.Items).ToList();
            rest = new List<CatalogItem>();
        }
        PrefetchItemBatches(priority, rest);
    }

    void PrefetchImages(IEnumerable<CatalogItem> items) =>
        PrefetchItemBatches(items.ToList(), Array.Empty<CatalogItem>());

    void PrefetchItemBatches(IReadOnlyList<CatalogItem> priorityItems, IReadOnlyList<CatalogItem> backgroundItems)
    {
        var all = priorityItems.Concat(backgroundItems).Where(i => !string.IsNullOrWhiteSpace(i.PosterUrl)).ToList();
        if (all.Count == 0) return;
        var ct = BeginImageBatch();

        // Pre-decode cached images OFF the UI thread (Conv.SharedImage freezes & caches BitmapImage in RAM thread-safely),
        // so setting item.LocalPosterPath never stalls the UI thread decoding 120 JPEGs at once.
        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(3, 3);

            async Task ProcessItemAsync(CatalogItem item)
            {
                if (string.IsNullOrWhiteSpace(item.PosterUrl) || ct.IsCancellationRequested) return;
                var existing = DiscoverImageCache.Default.TryGetExisting(item.PosterUrl);
                string? path = existing;
                if (path == null)
                {
                    try
                    {
                        await gate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            if (!ct.IsCancellationRequested)
                                path = await DiscoverImageCache.Default.GetOrDownloadAsync(item.PosterUrl, ct).ConfigureAwait(false);
                        }
                        finally { gate.Release(); }
                    }
                    catch (OperationCanceledException) { return; }
                }

                if (path == null || ct.IsCancellationRequested) return;

                // Warm Conv.SharedImage's frozen in-memory BitmapImage cache off the UI thread!
                try { _ = Conv.SharedImage.Convert(path, typeof(System.Windows.Media.ImageSource), "440", System.Globalization.CultureInfo.InvariantCulture); }
                catch { }

                if (!ct.IsCancellationRequested && item.LocalPosterPath != path)
                {
                    _ = Dispatcher.BeginInvoke(() => item.LocalPosterPath = path, DispatcherPriority.Background);
                }
            }

            // Finish visible top-row posters (first 3 rows x 8) first before processing off-screen cards.
            await Task.WhenAll(priorityItems.Select(ProcessItemAsync)).ConfigureAwait(false);
            if (!ct.IsCancellationRequested && backgroundItems.Count > 0)
            {
                foreach (var chunk in backgroundItems.Chunk(12))
                {
                    if (ct.IsCancellationRequested) break;
                    await Task.WhenAll(chunk.Select(ProcessItemAsync)).ConfigureAwait(false);
                }
            }
        }, ct);
    }

    void ShowState(bool loading = false, bool shelves = false, bool grid = false, bool empty = false, bool error = false)
    {
        LoadingView.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        ShelvesHost.Visibility = shelves ? Visibility.Visible : Visibility.Collapsed;
        GridHost.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        EmptyView.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ErrorView.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        var showHeader = (grid || empty) && IsGridMode;
        var inRowView = showHeader && _activeRowKey != null;
        GridBackBtn.Visibility = inRowView ? Visibility.Visible : Visibility.Collapsed;
        GridTitle.Visibility = showHeader ? Visibility.Visible : Visibility.Collapsed;
        // ALL rows are not filters: show top-left Back button instead of Clear filters.
        SetClearFiltersVisible(showHeader && !inRowView);
    }

    // Reserve ClearFiltersBtn layout width at all times (Hidden instead of Collapsed) to prevent CLS.
    void SetClearFiltersVisible(bool visible)
    {
        ClearFiltersBtn.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        ClearFiltersBtn.IsEnabled = visible;
        ClearFiltersBtn.Focusable = visible;
    }

    void ShowError(string message)
    {
        ErrorText.Text = message;
        ShowState(error: true);
    }

    static string DescribeError(Exception ex) => ex switch
    {
        HttpRequestException hre when hre.StatusCode != null => $"Could not load catalog (HTTP {(int)hre.StatusCode}).",
        HttpRequestException => "Could not reach the catalog service. Check your connection.",
        TaskCanceledException => "The catalog request timed out. Try again.",
        _ => "Something went wrong while loading the catalog.",
    };

    // ---- Events ----

    async void OnKindChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { CommandParameter: string kind }) return;
        _kindFilter = kind;
        _activeRowKey = null;

        // Keep the selected genre when switching between All / Movies / TV shows by matching in the target kind's list.
        if (_selectedGenre != null && _home != null)
        {
            _selectedGenre = MapGenreToKind(_selectedGenre, _kindFilter, _home);
            _gridSource = _selectedGenre?.Source;
        }
        if (_home != null) PopulateGenres(_home);
        await ExecuteGridQueryAsync(reset: true, focusFirst: true);
    }

    static List<CatalogItem> InterleaveItems(IReadOnlyList<CatalogItem> a, IReadOnlyList<CatalogItem> b)
    {
        var result = new List<CatalogItem>(a.Count + b.Count);
        int max = Math.Max(a.Count, b.Count);
        for (int i = 0; i < max; i++)
        {
            if (i < a.Count) result.Add(a[i]);
            if (i < b.Count) result.Add(b[i]);
        }
        return result;
    }

    static CatalogGenre? MapGenreToKind(CatalogGenre current, string targetKind, CatalogHome home)
    {
        if (targetKind == "all" || current.Kind == targetKind) return current;
        var target = targetKind == CatalogKind.Show ? home.ShowGenres : home.MovieGenres;
        var exact = target.FirstOrDefault(g => string.Equals(g.Name, current.Name, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        // Map well-known TMDB movie <-> TV combined genre names so switching kinds preserves intent.
        var aliases = new (string Movie, string Show)[]
        {
            ("Action", "Action & Adventure"),
            ("Adventure", "Action & Adventure"),
            ("Science Fiction", "Sci-Fi & Fantasy"),
            ("Fantasy", "Sci-Fi & Fantasy"),
            ("War", "War & Politics"),
        };
        foreach (var (m, s) in aliases)
        {
            var lookFor = targetKind == CatalogKind.Show && string.Equals(current.Name, m, StringComparison.OrdinalIgnoreCase) ? s
                : targetKind == CatalogKind.Movie && string.Equals(current.Name, s, StringComparison.OrdinalIgnoreCase) ? m
                : null;
            if (lookFor == null) continue;
            var mapped = target.FirstOrDefault(g => string.Equals(g.Name, lookFor, StringComparison.OrdinalIgnoreCase));
            if (mapped != null) return mapped;
        }
        return null;
    }

    async void OnGenreChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGenreChange) return;
        // If changed while the popup is still open (e.g. pressing Up/Down with keyboard), defer applying until DropDownClosed!
        if (GenreBox.IsDropDownOpen)
        {
            _pendingGenreApply = true;
            return;
        }
        await ApplySelectedGenreAsync();
    }

    async void OnGenreDropDownClosed(object? sender, EventArgs e)
    {
        if (!_pendingGenreApply) return;
        _pendingGenreApply = false;
        await ApplySelectedGenreAsync();
    }

    async Task ApplySelectedGenreAsync()
    {
        _activeRowKey = null;
        _selectedGenre = (GenreBox.SelectedItem as GenreChoice)?.Genre;
        _gridSource = _selectedGenre?.Source;
        await ExecuteGridQueryAsync(reset: true, focusFirst: true);
    }

    // Ensure mouse wheel smoothly scrolls the ComboBox dropdown popup instead of scrolling the Discover page behind it.
    void OnGenreDropDownOpened(object? sender, EventArgs e)
    {
        _pendingGenreApply = false;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (FindGenrePopupScrollViewer() is { } sv)
            {
                SmoothScroll.SetOwnsWheel(sv, true);
                sv.PreviewMouseWheel -= OnGenrePopupWheel;
                sv.PreviewMouseWheel += OnGenrePopupWheel;
            }
        }, DispatcherPriority.Loaded);
    }

    void OnGenreBoxWheel(object sender, MouseWheelEventArgs e)
    {
        if (!GenreBox.IsDropDownOpen) return;
        if (FindGenrePopupScrollViewer() is { } sv)
        {
            ScrollGenreViewer(sv, e.Delta);
            e.Handled = true;
        }
    }

    ScrollViewer? FindGenrePopupScrollViewer()
    {
        // Try standard template names first.
        foreach (var name in new[] { "PART_Popup", "Popup" })
        {
            if (GenreBox.Template?.FindName(name, GenreBox) is Popup { Child: DependencyObject child } &&
                FindDescendant<ScrollViewer>(child) is { } sv)
                return sv;
        }
        // Fallback: inspect open PopupRoot HwndSources belonging to this dispatcher.
        foreach (var src in PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>())
        {
            if (src.Dispatcher == Dispatcher && src.RootVisual is FrameworkElement root &&
                root.GetType().Name.Contains("PopupRoot", StringComparison.Ordinal) &&
                FindDescendant<ComboBoxItem>(root) != null &&
                FindDescendant<ScrollViewer>(root) is { } sv)
                return sv;
        }
        return null;
    }

    static void OnGenrePopupWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            ScrollGenreViewer(sv, e.Delta);
            e.Handled = true;
        }
    }

    static void ScrollGenreViewer(ScrollViewer sv, int delta)
    {
        if (sv.ScrollableHeight <= 0) return;
        // Handle both pixel-scrolling and logical (CanContentScroll=True) ScrollViewers cleanly.
        if (sv.CanContentScroll)
        {
            int steps = Math.Max(1, Math.Abs(delta) / 40);
            for (int i = 0; i < steps; i++)
            {
                if (delta > 0) sv.LineUp();
                else sv.LineDown();
            }
        }
        else
        {
            sv.ScrollToVerticalOffset(Math.Clamp(sv.VerticalOffset - delta * 0.6, 0, sv.ScrollableHeight));
        }
    }

    static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    void OnGenreKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && !GenreBox.IsDropDownOpen)
        {
            GenreBox.IsDropDownOpen = true;
            e.Handled = true;
        }
    }

    void OnFilterBarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is UIElement src && HandleArrowNavigation(e.Key, src))
        {
            e.Handled = true;
        }
    }

    async void OnGridBack(object sender, RoutedEventArgs e) =>
        await ReturnFromRowViewAsync(focusBack: FocusMode.GetKeyboard(Window.GetWindow(this)));

    void OnGridBackKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Right) { KindAll.Focus(); e.Handled = true; }
        else if (e.Key == Key.Down) { FocusFirstPoster(); e.Handled = true; }
        else if (e.Key == Key.Up) { HeaderFocusRequested?.Invoke(); e.Handled = true; }
    }

    async void OnClearFilters(object sender, RoutedEventArgs e)
    {
        _suppressGenreChange = true;
        try
        {
            _searchQuery = "";
            _selectedGenre = null;
            _activeRowKey = null;
            _gridSource = null;
            _lastLoadWasAppend = false;
            GenreBox.SelectedIndex = 0;
        }
        finally
        {
            _suppressGenreChange = false;
        }
        _searchTimer.Stop();
        ClearHeaderSearchRequested?.Invoke();
        KindAll.IsChecked = true;
        _kindFilter = "all";
        await ExecuteGridQueryAsync(reset: true, focusFirst: true);
    }

    async void OnLoadMore(object sender, RoutedEventArgs e) => await ExecuteGridQueryAsync(reset: false, focusFirst: true);

    async void OnRetry(object sender, RoutedEventArgs e)
    {
        if (IsGridMode) await ExecuteGridQueryAsync(reset: !(_lastLoadWasAppend && _gridItems.Count > 0), focusFirst: true);
        else
        {
            _focusFirstAfterLoad = true;
            await LoadHomeAsync();
        }
    }

    async void OnRetryTmdb(object sender, RoutedEventArgs e)
    {
        _bannerDismissed = false;
        CatalogService.ForceRetryTmdb();
        _focusFirstAfterLoad = true;
        await LoadHomeAsync();
    }

    void OnOpenSettings(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();

    void OnDismissBanner(object sender, RoutedEventArgs e)
    {
        _bannerDismissed = true;
        FallbackBanner.Visibility = Visibility.Collapsed;
    }

    void OnKeyboardPrefetch(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is DependencyObject d && FindAncestor<ListBoxItem>(d) is { DataContext: CatalogItem item }
            && _prefetchCandidate?.Key != item.Key)
        {
            SchedulePrefetch(item);
        }
    }

    void OnPointerPrefetch(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<ListBoxItem>(d) is { DataContext: CatalogItem item }
            && _prefetchCandidate?.Key != item.Key)
        {
            SchedulePrefetch(item);
        }
    }

    void OnGridClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(ResultsList, d) is ListBoxItem { DataContext: CatalogItem item })
        {
            int idx = ResultsList.Items.IndexOf(item);
            RememberOpenedItem(item, null, idx, isGrid: true);
            ItemInvoked?.Invoke(item);
        }
    }

    void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && ResultsList.SelectedItem is CatalogItem item)
        {
            int idx = ResultsList.SelectedIndex;
            RememberOpenedItem(item, null, idx, isGrid: true);
            ItemInvoked?.Invoke(item);
            e.Handled = true;
        }
        else if (e.OriginalSource is UIElement src && HandleArrowNavigation(e.Key, src))
        {
            e.Handled = true;
        }
    }
}
