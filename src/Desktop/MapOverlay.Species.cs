using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WikiMap = Apap.Games.AzurPromilia.WikiMap;

namespace Apap.Desktop;

internal sealed partial class MapOverlay
{
    private Window? _picker;

    // The map stays non-activating. Only this explicitly opened editor accepts IME input.
    private void OpenSpecies()
    {
        if (_picker != null || workspace.Automating) return;
        var options = workspace.DisplayOptions;
        var slots = WikiMap.Slots(options.SpeciesSlots);
        var names = workspace.SpeciesNames();
        int active = Math.Max(0, Array.IndexOf(slots, ""));
        var dpi = VisualTreeHelper.GetDpi(this);
        var dialog = new Window
        {
            Title = Program.Text("hud.species"), ShowInTaskbar = false, Topmost = true,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
            Background = Brushes.Transparent, FontFamily = new("Microsoft YaHei UI"), FontSize = 14,
            Width = Math.Min(400, _area.Width / dpi.DpiScaleX), Height = Math.Min(486, _area.Height / dpi.DpiScaleY),
            Left = (_area.X + _origin.X) / dpi.DpiScaleX, Top = _area.Y / dpi.DpiScaleY + Math.Max(0, (_origin.Y + 492 * _scale) / dpi.DpiScaleY - 486)
        };
        var panel = new DockPanel { Width = 360, Height = 444 };
        dialog.Content = new Border { Background = Paper, CornerRadius = new(18), BorderBrush = Edge.Brush, BorderThickness = new(1),
            Padding = new(16), Child = new Viewbox { Child = panel } };
        void Top(UIElement element) { DockPanel.SetDock(element, Dock.Top); panel.Children.Add(element); }
        Button ActionButton(string key, Action? action = null, bool primary = false)
        {
            var button = new Button { Content = Program.Text(key), Foreground = primary ? OnPrimary : Green,
                Background = primary ? Primary : Pale, BorderThickness = new(0), Padding = new(12, 6, 12, 6), Cursor = Cursors.Hand };
            if (action != null) button.Click += (_, _) => action();
            return button;
        }
        var all = new CheckBox { Content = Program.Text("hud.showAll"), Foreground = Fore, IsChecked = options.ShowAllSpecies, VerticalAlignment = VerticalAlignment.Center };
        var header = new DockPanel();
        DockPanel.SetDock(all, Dock.Right);
        header.Children.Add(all);
        header.Children.Add(new TextBlock { Text = dialog.Title, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Green });
        Top(header);
        var hint = new TextBlock { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Height = 38, Margin = new(0, 6, 0, 4) };
        Top(hint);
        var grid = new UniformGrid { Columns = 4, Rows = 2, Height = 76 };
        Top(grid);
        var search = new TextBox { MaxLength = 48, BorderBrush = Green, Background = Paper, Foreground = Fore, Padding = new(6), Margin = new(0, 6, 0, 6) };
        Top(new TextBlock { Text = Program.Text("hud.search"), Foreground = Muted, FontSize = 12, Margin = new(2, 8, 0, 0) });
        Top(search);
        var results = new ListBox { BorderBrush = Edge.Brush, Background = Paper, Foreground = Fore, FontSize = 15 };
        var empty = new TextBlock { Foreground = Muted, Margin = new(6), IsHitTestVisible = false };
        var footer = new DockPanel { Margin = new(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        panel.Children.Add(new Grid { Children = { results, empty } });
        var clear = ActionButton("hud.removeSlot");
        clear.Click += (_, _) => { slots[active] = ""; Edit(active); };
        footer.Children.Add(clear);
        var apply = ActionButton("common.apply", () =>
        {
            if (!workspace.Automating)
            {
                try { workspace.EditOverlay(options.IsSusuProfile, current => current with
                    { SpeciesSlots = slots, ShowAllSpecies = all.IsChecked == true }); }
                catch (Exception e) { workspace.NoteFault(e); hint.Text = Program.Text("app.error"); return; }
            }
            dialog.Close();
        }, true);
        DockPanel.SetDock(apply, Dock.Right);
        footer.Children.Add(apply);
        var cancel = ActionButton("common.cancel", dialog.Close);
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        cancel.Margin = new(0, 0, 8, 0);
        footer.Children.Add(cancel);

        void Hint() => hint.Text = Program.Text(options.MiniLayers?.Contains("kibo") != true && options.LargeLayers?.Contains("kibo") != true
            ? "hud.layerHint" : all.IsChecked != true && slots.All(string.IsNullOrEmpty) ? "hud.emptySlots" : "hud.slotHint");
        void Suggest()
        {
            var matches = WikiMap.Suggestions(names, search.Text, slots).ToArray();
            results.ItemsSource = matches;
            empty.Text = matches.Length > 0 ? "" : Program.Text(names.Length == 0 ? "hud.noCatalog" : "hud.noMatches");
            if (matches.Length > 0) results.ScrollIntoView(matches[0]);
        }
        void Edit(int slot)
        {
            active = slot;
            Hint();
            clear.IsEnabled = slots[active].Length > 0;
            for (int i = 0; i < slots.Length; i++)
            {
                var button = (Button)grid.Children[i];
                button.Content = $"{i + 1}  {(slots[i].Length == 0 ? "+" : slots[i])}";
                button.Background = i == active ? Pale : Paper;
                button.BorderBrush = i == active ? Green : Edge.Brush;
                button.Foreground = i == active ? Green : Fore;
            }
            if (search.Text.Length == 0) Suggest(); else search.Clear();
            search.Focus();
        }
        void Choose(string name)
        {
            slots[active] = name;
            all.IsChecked = false;
            int free = Array.IndexOf(slots, "", active + 1);
            if (free < 0) free = Array.IndexOf(slots, "");
            Edit(free < 0 ? active : free);
        }
        for (int i = 0; i < slots.Length; i++)
        {
            int index = i;
            var button = new Button { FontSize = 12, Margin = new(2), Cursor = Cursors.Hand };
            button.Click += (_, _) => Edit(index);
            grid.Children.Add(button);
        }
        all.Click += (_, _) => Hint();
        search.TextChanged += (_, _) => Suggest();
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && results.Items.Count > 0) { e.Handled = true; Choose((string)results.Items[0]); }
        };
        results.SelectionChanged += (_, _) => { if (results.SelectedItem is string name) Choose(name); };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Loaded += (_, _) => Edit(active);
        bool closing = false;
        dialog.Closing += (_, _) => closing = true;
        dialog.Deactivated += (_, _) => { if (!closing && dialog.IsVisible) dialog.Close(); };
        dialog.Closed += (_, _) => _picker = null;
        _picker = dialog;
        dialog.Show();
    }
}
