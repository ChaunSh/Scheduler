using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Scheduler.App.Helpers;
using Scheduler.Client.Layout;
using Scheduler.Client.Localization;
using Scheduler.Client.Modules;

namespace Scheduler.App.Views;

internal sealed partial class ModulesView : UserControl
{
    private readonly AppWindowContext _ctx;
    private readonly Window _owner;
    private readonly Action<string> _openSettings;
    private readonly AutoSuggestBox _search = new() { QueryIcon = new SymbolIcon(Symbol.Find) };
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly TextBlock _count = PluginUi.Text("", "CaptionTextBlockStyle");
    private readonly Button _install;
    private readonly Button _refresh = UiHelpers.IconButton("\uE72C");
    private readonly TextBlock _title = PluginUi.Text("", "SubtitleTextBlockStyle");
    private readonly Grid _header = new() { RowSpacing = 10, ColumnSpacing = 8 };
    private readonly Dictionary<string, ToggleSwitch> _toggles = new(StringComparer.Ordinal);
    private bool _compact;
    private bool _picking;
    private LocalizationService Lang => _ctx.I18n;
    private ModuleCatalog Catalog => _ctx.Modules;

    public ModulesView(AppWindowContext ctx, Window owner, Action<string> openSettings)
    {
        _ctx = ctx;
        _owner = owner;
        _openSettings = openSettings;
        _install = PluginUi.Button("", "ModulesInstall", true);
        _install.Click += OnInstallClick;
        _refresh.Click += (_, _) => Catalog.Refresh();
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel { Spacing = 3, Children = { _title, _count } };
        _header.Children.Add(heading);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center, Children = { _refresh, _install },
        };
        Grid.SetColumn(actions, 1);
        _header.Children.Add(actions);
        _search.TextChanged += (_, _) => Render();
        UiHelpers.AddSearchShortcut(this, () => _search);
        var panel = new StackPanel
        {
            Spacing = 12, Padding = new Thickness(0, 0, 16, 24), Children = { _header, _search, _list },
        };
        var inner = new Grid();
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 1000 });
        inner.Children.Add(panel);
        Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = inner,
        };
        SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 470;
            if (_compact == narrow) return;
            _compact = narrow;
            Grid.SetColumn(actions, narrow ? 0 : 1);
            Grid.SetRow(actions, narrow ? 1 : 0);
            actions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            Grid.SetColumnSpan(heading, narrow ? 2 : 1);
            Render();
        };
        ActualThemeChanged += (_, _) => Render();
        Loaded += (_, _) => Render();
        _ctx.I18n.LanguageChanged += Render;
        Catalog.Changed += Render;
        Render();
    }

    private void Render()
    {
        _toggles.Clear();
        _list.Children.Clear();
        var all = Catalog.Entries.ToList();
        _title.Text = Lang.Get("Modules.Title");
        _count.Text = Lang.Format("Modules.Count", all.Count(m => m.Enabled), all.Count(m => m.Installed));
        _count.Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this);
        _install.Content = Lang.Get("Modules.Install");
        _install.IsEnabled = !Catalog.IsReadOnly && !_picking;
        UiHelpers.SetAutomation(_install, "ModulesInstall", Lang.Get("Modules.Install"));
        ToolTipService.SetToolTip(_install, Lang.Get("Modules.File"));
        UiHelpers.SetAutomation(_refresh, "ModulesRefresh", Lang.Get("Common.Refresh"), true);
        _search.PlaceholderText = Lang.Get("Modules.Search");
        UiHelpers.SetAutomation(_search, "ModulesSearch", _search.PlaceholderText);
        if (Catalog.IsReadOnly)
        {
            _list.Children.Add(PluginUi.Text(Lang.Get("Modules.Error.Storage")));
            return;
        }

        var query = new LocalSearchQuery(_search.Text);
        var damaged = Catalog.Damaged.ToHashSet(StringComparer.Ordinal);
        var filtered = all.Where(m => !damaged.Contains(m.Id) &&
            query.Matches(m.Id, m.Manifest.Name, m.Manifest.NameZh, m.Manifest.Author,
                m.Manifest.Description, m.Manifest.DescriptionZh)).ToList();
        void Section(string title)
        {
            var header = PluginUi.Text(Lang.Get(title), "BodyStrongTextBlockStyle");
            header.Margin = new Thickness(1, 8, 0, 4);
            _list.Children.Add(header);
        }
        if (damaged.Count > 0)
        {
            Section("Modules.Corrupt");
            _list.Children.Add(UiHelpers.CreateSecondaryText(Lang.Get("Modules.CorruptHint"), true, this));
            foreach (string id in damaged)
            {
                var remove = PluginUi.Button(Lang.Get("Modules.Remove"), "ModulesForget_" + id);
                remove.Click += async (_, _) => await RemoveAsync(id, id);
                _list.Children.Add(new StackPanel { Spacing = 4, Children = { PluginUi.Text(id), remove } });
            }
        }
        if (filtered.Count == 0 && !query.IsEmpty)
        {
            _list.Children.Add(PluginUi.Text(Lang.Get("Modules.Empty")));
            return;
        }
        if (filtered.Any(m => m.Package.IsBundled))
        {
            Section("Modules.Bundled");
            foreach (var entry in filtered.Where(m => m.Package.IsBundled)) _list.Children.Add(Entry(entry));
        }
        if (query.IsEmpty || filtered.Any(m => !m.Package.IsBundled))
        {
            Section("Modules.Extensions");
            foreach (var entry in filtered.Where(m => !m.Package.IsBundled)) _list.Children.Add(Entry(entry));
            if (!all.Any(m => !m.Package.IsBundled))
                _list.Children.Add(UiHelpers.CreateSecondaryText(Lang.Get("Modules.NoExtensions"), scope: this));
        }
    }

    private Border Entry(ModuleEntry entry)
    {
        var pkg = entry.Package;
        var manifest = pkg.Manifest;
        string name = manifest.DisplayName(Lang.IsChinese);
        var row = new Grid { ColumnSpacing = _compact ? 6 : 12, Padding = new Thickness(_compact ? 10 : 15, 12, 8, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (!_compact)
        {
            string glyph = entry.Id switch
            {
                ModuleIds.Tablink => "\uE7F4", ModuleIds.Canvas => "\uE9D5", ModuleIds.Mail => "\uE715",
                ModuleIds.Widget => "\uE8A9", ModuleIds.Hkust => "\uE8F1", ModuleIds.Table => "\uE80A",
                _ => PluginUi.Glyph(manifest.Pages.FirstOrDefault()?.Icon ?? "document"),
            };
            row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 19, Width = 24,
                Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this) });
        }
        var title = PluginUi.Text(name, "BodyStrongTextBlockStyle");
        var subtitle = UiHelpers.CreateSecondaryText(pkg.IsBundled ? manifest.Summary(Lang.IsChinese)
            : Lang.Format("Modules.Author", manifest.Author, manifest.Version), true, this);
        var detail = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, subtitle } };
        if (!pkg.IsBundled)
        {
            var summary = UiHelpers.CreateSecondaryText(manifest.Summary(Lang.IsChinese), true, this);
            summary.MaxLines = 2;
            summary.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.Children.Insert(1, summary);
            ToolTipService.SetToolTip(summary, summary.Text);
        }
        Grid.SetColumn(detail, 1);
        row.Children.Add(detail);
        if (entry.Installed)
        {
            var toggle = new ToggleSwitch
            {
                OnContent = "", OffContent = "", IsOn = entry.Enabled, MinWidth = 44, Width = 46,
                VerticalAlignment = VerticalAlignment.Center,
            };
            UiHelpers.SetAutomation(toggle, "ModulesToggle_" + entry.Id, Lang.Format("Modules.Enable", name), true);
            _toggles.Add(entry.Id, toggle);
            toggle.Toggled += (_, _) =>
            {
                if (!toggle.IsLoaded || toggle.IsOn == entry.Enabled) return;
                try
                {
                    var focus = toggle.FocusState;
                    Catalog.SetEnabled(entry.Id, toggle.IsOn);
                    if (focus == FocusState.Keyboard && _toggles.TryGetValue(entry.Id, out var replacement))
                        DispatcherQueue.TryEnqueue(() => { if (replacement.IsLoaded) replacement.Focus(focus); });
                }
                catch (Exception ex) { toggle.IsOn = entry.Enabled; Fail(ex); }
            };
            Grid.SetColumn(toggle, 2);
            row.Children.Add(toggle);
        }
        else
        {
            var restore = PluginUi.Button(Lang.Get("Modules.Restore"), "ModulesRestore_" + entry.Id);
            restore.Click += (_, _) =>
            {
                try { Catalog.Restore(entry.Id); _ctx.Notify(Lang.Format("Modules.Installed", name)); }
                catch (Exception ex) { Fail(ex); }
            };
            Grid.SetColumn(restore, 2);
            row.Children.Add(restore);
        }
        var more = UiHelpers.IconButton("\uE712", 16);
        UiHelpers.SetAutomation(more, "ModulesMore_" + entry.Id, Lang.Format("Modules.More", name), true);
        var menu = new MenuFlyout();
        void Option(string key, string glyph, Func<Task> act)
        {
            var item = new MenuFlyoutItem { Text = Lang.Get(key), Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) =>
            {
                try { await act(); }
                catch (Exception ex) { Fail(ex); }
            };
            menu.Items.Add(item);
        }
        if (entry.Enabled && manifest.Settings.Length != 0)
            Option("Modules.PluginSettings", "\uE713", async () =>
            {
                if (await PluginUi.ShowSettingsAsync(_ctx, this, pkg)) _ctx.Notify(Lang.Get("Common.SavedNotice"));
            });
        if (entry.Enabled && entry.Id is ModuleIds.Widget or ModuleIds.Canvas or ModuleIds.Mail or ModuleIds.Tablink)
            Option("Modules.Configure", "\uE713", () => { _openSettings(entry.Id); return Task.CompletedTask; });
        Option("Modules.Details", "\uE946", () => ReviewAsync(pkg, false, null));
        if (entry.Enabled && manifest.LoginUrl != null)
            Option("Modules.Logout", "\uE8AC", () =>
            {
                Catalog.Logout(pkg);
                _ctx.Notify(Lang.Get("Modules.LoggedOut"));
                return Task.CompletedTask;
            });
        if (entry.Installed)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Option("Modules.Remove", "\uE74D", () => RemoveAsync(entry.Id, name));
        }
        more.Flyout = menu;
        Grid.SetColumn(more, 3);
        row.Children.Add(more);
        return new Border
        {
            Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this), BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.ControlRadius, Child = row,
        };
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (_picking) return;
        _picking = true;
        _install.IsEnabled = false;
        try
        {
            var path = await PluginUi.PickAsync(_owner, [".schedplugin", ".json", ".zip"]);
            if (path != null) await InstallAsync(new LocalPluginSource(path));
        }
        catch (Exception ex) { Fail(ex); }
        finally { _picking = false; _install.IsEnabled = !Catalog.IsReadOnly; }
    }

    internal async Task InstallAsync(IPluginSource source)
    {
        var candidate = await source.ReadAsync();
        if (!IsLoaded || XamlRoot == null) return;
        var previous = Catalog.Entries.FirstOrDefault(m => m.Id == candidate.Id);
        if (previous != null && Version.Parse(previous.Manifest.Version) >= Version.Parse(candidate.Manifest.Version))
            throw new PluginException("Older");
        if (!await ReviewAsync(candidate, true, previous?.Manifest)) return;
        Catalog.Install(candidate);
        _search.Text = "";
        _ctx.Notify(Lang.Format("Modules.Installed", candidate.Manifest.DisplayName(Lang.IsChinese)));
    }

    private async Task<bool> ReviewAsync(PluginPackage pkg, bool install, PluginManifest? previous)
    {
        if (XamlRoot is null) return false;
        var m = pkg.Manifest;
        var content = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 12, 4) };
        void Note(string label) => content.Children.Add(UiHelpers.CreateSecondaryText(label, true, this));
        Note(Lang.Format("Modules.Author", m.Author, m.Version));
        Note(m.Id + " · " + Lang.Get(pkg.IsBundled ? "Modules.Bundled" : "Modules.Origin"));
        if (previous != null)
            content.Children.Add(PluginUi.Text(Lang.Format("Modules.Replace", previous.DisplayName(Lang.IsChinese),
                previous.Version, m.Version), "BodyStrongTextBlockStyle"));
        if (previous is not null && previous.Author != m.Author)
            content.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Message = Lang.Format("Modules.PreviousAuthor", previous.Author),
            });
        content.Children.Add(PluginUi.Text(m.Summary(Lang.IsChinese)));
        content.Children.Add(PluginUi.Text(Lang.Get("Modules.Permissions"), "BodyStrongTextBlockStyle"));
        foreach (var permission in m.Permissions)
        {
            string key = "Modules.Per" + char.ToUpperInvariant(permission[0]) + permission[1..];
            content.Children.Add(PluginUi.Text("•  " + Lang.Get(key)));
        }
        if (m.Importer?.Portal != null) Note(m.Importer.Portal);
        if (m.Pages.Length > 0) Note(string.Join(" · ", m.Pages.Select(p =>
            Lang.IsChinese && p.TitleZh != null ? p.TitleZh : p.Title)));
        if (pkg.HasScript)
            content.Children.Add(PluginUi.Text(Lang.Get("Modules.ScriptNotice"), "BodyStrongTextBlockStyle"));
        if (m.NetworkHosts.Length > 0)
            content.Children.Add(PluginUi.Text(PluginUi.NetworkNotice(Lang, m)));
        if (!pkg.IsBundled)
        {
            Note("SHA-256");
            var digest = PluginUi.Text(pkg.Digest, "CaptionTextBlockStyle");
            digest.IsTextSelectionEnabled = true;
            content.Children.Add(digest);
        }
        var dialog = new ContentDialog
        {
            Title = m.DisplayName(Lang.IsChinese), XamlRoot = XamlRoot,
            Content = new ScrollViewer { Content = content, MaxHeight = Math.Clamp(XamlRoot.Size.Height - 240, 150, 500) },
            PrimaryButtonText = !install ? "" : Lang.Get(previous == null ? "Modules.Install" : "Modules.Update"),
            CloseButtonText = Lang.Get(install ? "Common.Cancel" : "Calendar.Close"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (install && m.NetworkHosts.Length > 0)
        {
            var label = Lang.Get(m.LoginUrl == null ? "Modules.NetworkGrant" : "Modules.LoginGrant");
            var grant = new CheckBox { Content = PluginUi.Text(label) };
            UiHelpers.SetAutomation(grant, "PluginNetworkGrant", label);
            dialog.IsPrimaryButtonEnabled = false;
            grant.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
            grant.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
            content.Children.Add(grant);
        }
        UiHelpers.SetAutomation(dialog, "ModuleReviewDialog", m.DisplayName(Lang.IsChinese));
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task RemoveAsync(string id, string title)
    {
        try
        {
            if (XamlRoot == null || !await UiHelpers.ConfirmAsync(this, Lang.Format("Modules.RemoveTitle", title),
                Lang.Get("Modules.RemoveBody"), Lang.Get("Modules.Remove"), Lang)) return;
            Catalog.Remove(id);
            _ctx.Notify(Lang.Format("Modules.Removed", title));
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception ex) => _ctx.Notify(PluginUi.Message(Lang, ex), true);
}
