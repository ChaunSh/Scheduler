using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.Controls;
using Scheduler.Client.Modules;

namespace Scheduler.App.Views;

/// <summary>Independent navigation target backed by native controls, never plugin-supplied XAML or HTML.</summary>
internal sealed partial class PluginSurfacePage : UserControl
{
    private readonly AppWindowContext _ctx;
    private readonly PluginRoute _route;
    private readonly StackPanel _form = new() { Spacing = 14, MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _result = new() { Spacing = 10 };
    private readonly Border _resultCard = new()
    {
        Visibility = Visibility.Collapsed,
        Padding = new Thickness(18, 14, 18, 10), CornerRadius = UiHelpers.ControlRadius,
        BorderThickness = new Thickness(1)
    };
    private readonly ProgressBar _busy = new() { Height = 3, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = PluginUi.Text("");
    private readonly PluginFields _fields;
    private Action? _cancelWork;
    private Button? _submit;
    private readonly Button _logout;

    public PluginSurfacePage(AppWindowContext ctx, PluginRoute route)
    {
        _ctx = ctx;
        _route = route;
        var lang = ctx.I18n;
        var pkg = route.Module.Package;
        _logout = PluginUi.Button(lang.Get("Modules.Logout"), "PluginLogout");
        _logout.Click += (_, _) =>
        {
            ctx.Modules.Logout(pkg);
            _result.Children.Clear();
            _resultCard.Visibility = _status.Visibility = _logout.Visibility = Visibility.Collapsed;
            ctx.Notify(lang.Get("Modules.LoggedOut"));
        };
        var page = route.Page;
        var outer = new Grid { Padding = new Thickness(22, 6, 22, 28) };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 680 });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
        outer.Children.Add(_form);
        Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = outer,
        };
        var byline = new Grid { ColumnSpacing = 12 };
        byline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        byline.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var source = UiHelpers.CreateSecondaryText(lang.Format("Modules.PluginOf",
            pkg.Manifest.DisplayName(lang.IsChinese), pkg.Manifest.Author), true, this);
        source.VerticalAlignment = VerticalAlignment.Center;
        byline.Children.Add(source);
        if (pkg.Manifest.Settings.Length > 0)
        {
            var settings = UiHelpers.IconButton("\uE713", 16);
            UiHelpers.SetAutomation(settings, "PluginPageSettings", lang.Get("Modules.PluginSettings"), true);
            settings.Click += async (_, _) =>
            {
                try
                {
                    if (await PluginUi.ShowSettingsAsync(ctx, this, pkg))
                    {
                        _cancelWork?.Invoke();
                        _result.Children.Clear();
                        _resultCard.Visibility = _status.Visibility = Visibility.Collapsed;
                        ctx.Notify(lang.Get("Common.SavedNotice"));
                    }
                }
                catch (Exception ex) { ctx.Notify(PluginUi.Message(lang, ex), true); }
            };
            Grid.SetColumn(settings, 1);
            byline.Children.Add(settings);
        }
        _form.Children.Add(byline);
        var description = lang.IsChinese && page.BodyZh != null ? page.BodyZh : page.Body;
        if (!string.IsNullOrEmpty(description)) _form.Children.Add(PluginUi.Text(description));
        _fields = new PluginFields(page.Fields, lang.IsChinese, _form);
        if (page.Action != null)
        {
            if (pkg.Manifest.NetworkHosts.Length > 0)
                _form.Children.Add(UiHelpers.CreateSecondaryText(PluginUi.NetworkNotice(lang, pkg.Manifest), true, this));
            _submit = PluginUi.Button(lang.IsChinese && page.ActionZh != null ? page.ActionZh : page.Action,
                "PluginRun", true);
            _submit.Click += OnSubmit;
            var actions = new WrappingButtonPanel { Spacing = 8, Children = { _submit, _logout } };
            _form.Children.Add(actions);
            Loaded += (_, _) => UpdateSession();
            _form.Children.Add(_busy);
            _status.Visibility = Visibility.Collapsed;
            _form.Children.Add(_status);
            _resultCard.Child = _result;
            _form.Children.Add(_resultCard);
            ActualThemeChanged += (_, _) => StyleResult();
            Loaded += (_, _) => StyleResult();
        }
        UiHelpers.SetAutomation(this, route.Tag + "/content", route.Label(lang.IsChinese));
        Unloaded += (_, _) => _cancelWork?.Invoke();
    }

    private void UpdateSession() =>
        _logout.Visibility = _ctx.Modules.HasSession(_route.Module.Package) ? Visibility.Visible : Visibility.Collapsed;

    private void StyleResult()
    {
        _resultCard.Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this);
        _resultCard.BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this);
    }

    private async void OnSubmit(object sender, RoutedEventArgs e)
    {
        if (_cancelWork != null || _submit is null) return;
        using var work = new CancellationTokenSource();
        _cancelWork = work.Cancel;
        _submit.IsEnabled = false;
        _logout.IsEnabled = false;
        _result.Children.Clear();
        _resultCard.Visibility = _status.Visibility = Visibility.Collapsed;
        _busy.Visibility = Visibility.Visible;
        _busy.IsIndeterminate = true;
        try
        {
            var package = _route.Module.Package;
            if (package.Manifest.LoginUrl != null && !_ctx.Modules.HasSession(package)
                && !await PluginLogin.ShowAsync(_ctx, package, work.Token)) return;
            work.Token.ThrowIfCancellationRequested();
            var response = await new PluginRuntime(_ctx.Modules)
                .RunPageAsync(_route, _fields.Read(), _ctx.I18n.IsChinese, work.Token);
            if (work.IsCancellationRequested || !IsLoaded) return;
            if (response.Text.Length != 0)
            {
                var message = PluginUi.Text(response.Text, "BodyStrongTextBlockStyle");
                message.IsTextSelectionEnabled = true;
                _result.Children.Add(message);
            }
            foreach (var row in response.Rows)
            {
                var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(0, 8, 0, 8) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
                grid.Children.Add(UiHelpers.CreateSecondaryText(row.Label, scope: this));
                var value = PluginUi.Text(row.Value, "BodyStrongTextBlockStyle");
                value.IsTextSelectionEnabled = true;
                Grid.SetColumn(value, 1);
                grid.Children.Add(value);
                _result.Children.Add(grid);
            }
            _resultCard.Visibility = Visibility.Visible;
            _resultCard.StartBringIntoView();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _status.Text = PluginUi.Message(_ctx.I18n, ex);
            _status.Foreground = UiHelpers.Theme("SystemFillColorCriticalBrush", this);
            _status.Visibility = Visibility.Visible;
        }
        finally
        {
            _busy.IsIndeterminate = false;
            _busy.Visibility = Visibility.Collapsed;
            _submit.IsEnabled = true;
            _logout.IsEnabled = true;
            UpdateSession();
            _cancelWork = null;
        }
    }
}
