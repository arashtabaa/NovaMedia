using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Lumina.Subtitles;

namespace Lumina;

/// <summary>
/// Picks a subtitle font from the families installed on this PC. Every row is set in its own
/// font with a Persian and an English sample, families that can set Persian by themselves are
/// marked and can be filtered to, and the preview at the top follows the highlighted row.
/// A saved name that is not installed stays in the list, marked custom, and can also be typed.
/// </summary>
public sealed class FontPickerDialog : Window
{
    readonly string _current;
    readonly SubtitlePreview _preview = new();
    readonly TextBox _search;
    readonly ToggleButton _persianOnly;
    readonly ListBox _list;
    readonly TextBox _custom;
    readonly Button _use;
    List<FontChoice> _all;
    bool _loaded;

    FontPickerDialog(string current)
    {
        _current = current.Trim();
        _all = FontCatalog.WithCurrent(Array.Empty<FontChoice>(), _current);

        Title = "Subtitle font";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Width = 680;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = (FontFamily)Application.Current.FindResource("Lumina.Font.Text");

        var title = new TextBlock { Text = "Subtitle font", Style = Res<Style>("Lumina.Text.Section") };
        var body = new TextBlock
        {
            Text = "Every font installed on this PC, each shown with a Persian and an English sample. Fonts marked Persian can set Persian subtitles by themselves; the others fall back to another face for Persian letters.",
            Style = Res<Style>("Lumina.Text.Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 14),
            LineHeight = 20,
        };

        _search = new TextBox { Style = Res<Style>("Lumina.Search"), Tag = "Search fonts" };
        System.Windows.Automation.AutomationProperties.SetName(_search, "Search fonts");
        var glass = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = Wpf.Ui.Controls.SymbolRegular.Search20, FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0), IsHitTestVisible = false,
        };
        glass.SetResourceReference(Control.ForegroundProperty, "Lumina.Brush.TextMuted");
        var searchField = new Grid { Children = { _search, glass } };

        _persianOnly = new ToggleButton
        {
            Style = Res<Style>("Lumina.Toggle"),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(_persianOnly, "Show only Persian capable fonts");
        var persianLabel = new TextBlock
        {
            Text = "Persian capable",
            Style = Res<Style>("Lumina.Text.Label"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
        };
        var persianSwitch = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { persianLabel, _persianOnly },
        };
        var tools = new Grid { Margin = new Thickness(0, 14, 0, 10) };
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.Children.Add(searchField);
        Grid.SetColumn(persianSwitch, 1);
        tools.Children.Add(persianSwitch);

        _list = new ListBox
        {
            Style = Res<Style>("Lumina.Row.List"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = RowTemplate(),
            // Hundreds of families: only the visible rows get containers.
            ItemsPanel = (ItemsPanelTemplate)System.Windows.Markup.XamlReader.Parse(
                "<ItemsPanelTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
                "<VirtualizingStackPanel Orientation='Vertical' /></ItemsPanelTemplate>"),
        };
        _list.ItemContainerStyle = RowContainerStyle();
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_list, true);
        System.Windows.Automation.AutomationProperties.SetName(_list, "Installed fonts");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
        var listCard = new Border
        {
            Style = Res<Style>("Lumina.Group"),
            Padding = new Thickness(6),
            Child = _list,
        };

        _custom = new TextBox
        {
            Style = Res<Style>("Lumina.Input"),
            Tag = "Custom font name (advanced)",
            Text = _all.Any(f => f.Custom) ? _current : "",
        };
        System.Windows.Automation.AutomationProperties.SetName(_custom, "Custom font name");
        var customUse = new Button
        {
            Content = "Use custom name",
            Style = Res<Style>("Lumina.Btn.Secondary"),
            Margin = new Thickness(10, 0, 0, 0),
        };
        System.Windows.Automation.AutomationProperties.SetName(customUse, "Use the custom font name");
        var customRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        customRow.Children.Add(_custom);
        Grid.SetColumn(customUse, 1);
        customRow.Children.Add(customUse);

        var cancel = new Button { Content = "Cancel", Style = Res<Style>("Lumina.Btn.Secondary"), IsCancel = true };
        _use = new Button
        {
            Content = "Use font",
            Style = Res<Style>("Lumina.Btn.Primary"),
            IsDefault = true,
            Margin = new Thickness(10, 0, 0, 0),
            MinHeight = 40,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
            Children = { cancel, _use },
        };

        var stack = new DockPanel();
        foreach (var (el, dock) in new (UIElement, Dock)[]
        {
            (title, Dock.Top), (body, Dock.Top), (_preview, Dock.Top), (tools, Dock.Top),
            (buttons, Dock.Bottom), (customRow, Dock.Bottom),
        })
        {
            DockPanel.SetDock(el, dock);
            stack.Children.Add(el);
        }
        stack.Children.Add(listCard);   // fills what is left

        var card = new Border
        {
            CornerRadius = (CornerRadius)Application.Current.FindResource("Lumina.Radius.Surface"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(26, 24, 26, 20),
            Child = stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 40, ShadowDepth = 10, Opacity = 0.55, Color = Colors.Black, Direction = 270,
            },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Lumina.Brush.SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "Lumina.Brush.AuroraBorder");
        Content = new Grid { Margin = new Thickness(24), Children = { card } };

        _search.TextChanged += (_, _) => Refill(keepSelection: false);
        _persianOnly.Click += (_, _) => Refill(keepSelection: true);
        _list.SelectionChanged += (_, _) => SyncPreview();
        _list.MouseDoubleClick += (_, _) => Choose(SelectedName());
        _use.Click += (_, _) => Choose(SelectedName());
        cancel.Click += (_, _) => DialogResult = false;
        customUse.Click += (_, _) => Choose(_custom.Text.Trim());
        _custom.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Choose(_custom.Text.Trim()); e.Handled = true; } };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Down && _list.Items.Count > 0)
            {
                if (_list.SelectedIndex < 0) _list.SelectedIndex = 0;
                if (_list.ItemContainerGenerator.ContainerFromIndex(_list.SelectedIndex) is ListBoxItem item) item.Focus();
                else _list.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter) { Choose(SelectedName()); e.Handled = true; }
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Choose(SelectedName()); e.Handled = true; }
        };
        MouseLeftButtonDown += (_, e) =>
        {
            // Dragging the card moves the dialog, since it has no title bar, but not from a control.
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is Border or Grid or TextBlock)
                DragMove();
        };
        DialogNav.Attach(this);
        Loaded += async (_, _) =>
        {
            Refill(keepSelection: true);
            _search.Focus();
            if (_loaded) return;
            _loaded = true;
            // Reading every family's glyph coverage takes a moment; the list is usable meanwhile
            // with the saved name in place, then fills in with the installed families.
            var installed = await Task.Run(FontCatalog.Installed);
            if (!IsVisible) return;
            _all = FontCatalog.WithCurrent(installed, _current);
            Refill(keepSelection: true);
        };
    }

    static T Res<T>(string key) => (T)Application.Current.FindResource(key);

    string? SelectedName() => (_list.SelectedItem as FontChoice)?.Name;

    void Choose(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        Chosen = name.Trim();
        DialogResult = true;
    }

    public string? Chosen { get; private set; }

    void Refill(bool keepSelection)
    {
        var keep = keepSelection ? SelectedName() ?? _current : null;
        var rows = FontCatalog.Filter(_all, _search.Text, _persianOnly.IsChecked == true);
        _list.ItemsSource = rows;
        var at = keep is null ? -1 : rows.FindIndex(f => string.Equals(f.Name, keep, StringComparison.OrdinalIgnoreCase));
        _list.SelectedIndex = at >= 0 ? at : rows.Count > 0 ? 0 : -1;
        if (_list.SelectedItem is { } selected) _list.ScrollIntoView(selected);
        SyncPreview();
    }

    void SyncPreview()
    {
        var name = SelectedName();
        _use.IsEnabled = name is { Length: > 0 };
        _preview.Refresh(SubtitleAppearance.FromSettings(), name ?? _current);
    }

    /// <summary>Show the picker. Returns the chosen font name, or null when cancelled; cancelling changes nothing.</summary>
    public static string? Pick(Window? owner, string current)
    {
        var dialog = new FontPickerDialog(current) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Chosen : null;
    }

    /// <summary>The shared row look, plus a visible selected state and rows named by font for screen readers.</summary>
    static Style RowContainerStyle()
    {
        const string xaml = @"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
    xmlns:app='clr-namespace:Lumina'
    TargetType='ListBoxItem' BasedOn='{StaticResource Lumina.Row.Item}'>
  <Setter Property='AutomationProperties.Name' Value='{Binding Name}' />
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ListBoxItem'>
        <Border x:Name='Bg' CornerRadius='{StaticResource Lumina.Radius.Control}' Background='Transparent'
                BorderThickness='2' BorderBrush='Transparent'>
          <ContentPresenter />
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='Bg' Property='Background' Value='{DynamicResource Lumina.Brush.Surface}' />
          </Trigger>
          <Trigger Property='IsSelected' Value='True'>
            <Setter TargetName='Bg' Property='Background' Value='{DynamicResource Lumina.Brush.SurfaceHover}' />
          </Trigger>
          <MultiTrigger>
            <MultiTrigger.Conditions>
              <Condition Property='IsKeyboardFocusWithin' Value='True' />
              <Condition Property='app:FocusMode.Keyboard' Value='True' />
            </MultiTrigger.Conditions>
            <Setter TargetName='Bg' Property='BorderBrush' Value='{DynamicResource Lumina.Brush.Accent}' />
          </MultiTrigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
        return (Style)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    static DataTemplate RowTemplate()
    {
        // Each row set in its own font: the name, then the Persian and English samples.
        const string xaml = @"<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Grid Margin='10,7,10,7'>
    <Grid.ColumnDefinitions>
      <ColumnDefinition Width='*' />
      <ColumnDefinition Width='Auto' />
    </Grid.ColumnDefinitions>
    <StackPanel>
      <TextBlock Text='{Binding Name}' FontFamily='{Binding Name}' FontSize='16' FontWeight='SemiBold'
                 Foreground='{DynamicResource Lumina.Brush.Text}' TextTrimming='CharacterEllipsis' />
      <TextBlock FontFamily='{Binding Name}' FontSize='15' Margin='0,3,0,0'
                 Foreground='{DynamicResource Lumina.Brush.TextMuted}' TextTrimming='CharacterEllipsis'>
        <Run Text='بعضی راه ها را فقط یک بار میشود رفت.' /><Run Text='   The quick brown fox' />
      </TextBlock>
    </StackPanel>
    <StackPanel Grid.Column='1' Orientation='Horizontal' VerticalAlignment='Center' Margin='12,0,0,0'>
      <Border x:Name='PersianBadge' CornerRadius='9' Padding='8,2,8,3' Background='{DynamicResource Lumina.Brush.AccentFill}'>
        <TextBlock Text='Persian' FontSize='11' FontWeight='SemiBold' Foreground='{DynamicResource Lumina.Brush.OnAccent}' />
      </Border>
      <Border x:Name='CustomBadge' CornerRadius='9' Padding='8,2,8,3' Margin='6,0,0,0'
              Background='{DynamicResource Lumina.Brush.SurfaceHover}'>
        <TextBlock Text='Custom' FontSize='11' FontWeight='SemiBold' Foreground='{DynamicResource Lumina.Brush.TextMuted}' />
      </Border>
    </StackPanel>
  </Grid>
  <DataTemplate.Triggers>
    <DataTrigger Binding='{Binding PersianCapable}' Value='False'>
      <Setter TargetName='PersianBadge' Property='Visibility' Value='Collapsed' />
    </DataTrigger>
    <DataTrigger Binding='{Binding Custom}' Value='False'>
      <Setter TargetName='CustomBadge' Property='Visibility' Value='Collapsed' />
    </DataTrigger>
  </DataTemplate.Triggers>
</DataTemplate>";
        return (DataTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }
}
