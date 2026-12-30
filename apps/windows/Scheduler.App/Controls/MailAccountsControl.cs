using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Scheduler.App.Helpers;
using Scheduler.Client.Models;

namespace Scheduler.App.Controls;

internal sealed class MailAccountsControl : UserControl
{
    private readonly AppWindowContext _ctx;
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly Button _add = new() { Style = UiHelpers.AppStyle("AccentButtonStyle") };
    private List<MailAccountInfoDto> _accounts = [];
    private bool _editing;
    private int _version;

    public MailAccountsControl(AppWindowContext ctx)
    {
        _ctx = ctx;
        _add.Click += async (_, _) => await ConfigureAsync(null);
        UiHelpers.SetAutomation(_add, "MailAddAccountButton");
        Content = new StackPanel { Spacing = 12, Children = { _add, _rows } };
        _ctx.I18n.LanguageChanged += Render;
        ActualThemeChanged += (_, _) => Render();
        Render();
    }

    public async Task ReloadAsync()
    {
        if (_ctx.Api is null) return;
        var version = ++_version;
        var accounts = await _ctx.Api.ListMailAccountsAsync();
        if (version != _version) return;
        _accounts = accounts;
        Render();
    }

    private void Render()
    {
        var lang = _ctx.I18n;
        _add.Content = lang.Get("Mail.AddMailboxButton");
        _rows.Children.Clear();
        if (_accounts.Count == 0)
            _rows.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Mail.EmptyHint"), false, this));

        foreach (var account in _accounts)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var protocol = account.ProviderKind == MailProviderKind.M365OAuth2 ? "Microsoft 365" : "IMAP";
            row.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = account.Email, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    UiHelpers.CreateSecondaryText($"{protocol}  ·  {account.Host}:{account.Port}", caption: true, this)
                }
            });
            var edit = new Button { Content = lang.Get("Mail.FilterRulesButton") };
            UiHelpers.SetAutomation(edit, $"MailRules_{account.Id}");
            edit.Click += async (_, _) => await ConfigureAsync(account);
            var remove = UiHelpers.IconButton("\uE74D");
            UiHelpers.SetAutomation(remove, $"MailRemove_{account.Id}", lang.Get("Common.Delete"), alsoToolTip: true);
            remove.Click += async (_, _) =>
            {
                if (_ctx.Api is null || _editing || XamlRoot is null) return;
                _editing = true;
                try
                {
                    if (!await UiHelpers.ConfirmAsync(this, lang.Get("Common.DeleteTitle"), account.Email,
                        lang.Get("Common.Delete"), lang)) return;
                    await _ctx.Api.DeleteMailAccountAsync(account.Id);
                    await _ctx.RefreshCacheAsync();
                    await ReloadAsync();
                }
                catch (Exception ex) { _ctx.Notify(ex.Message, true); }
                finally { _editing = false; }
            };
            Grid.SetColumn(edit, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(edit);
            row.Children.Add(remove);
            _rows.Children.Add(new Border
            {
                Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
                BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                BorderThickness = new Thickness(1),
                CornerRadius = UiHelpers.OverlayRadius,
                Padding = new Thickness(12, 8, 8, 8),
                Child = row
            });
        }
    }

    private static List<string> ParseRules(TextBox box) => box.Text
        .Split([',', '，', ';', '；', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private async Task ConfigureAsync(MailAccountInfoDto? existing)
    {
        var api = _ctx.Api;
        if (api is null || _editing) return;
        _editing = true;
        try
        {
            var rules = existing is null ? await api.GetMailFilterAsync() : await api.GetAccountFilterAsync(existing.Id);
            if (XamlRoot is null) return;
            var lang = _ctx.I18n;
            var fields = new StackPanel { Spacing = 12 };
            var protocol = new ComboBox
            {
                Header = lang.Get("Mail.ProtocolLabel"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "Microsoft 365 (OAuth 2.0)", "IMAP" },
                SelectedIndex = 0
            };
            var email = new TextBox { Header = lang.Get("Mail.EmailLabel"), PlaceholderText = "student@example.edu" };
            var clientId = new TextBox { Header = "OAuth2 Client ID", Text = _ctx.Preferences.ThunderbirdClientId };
            var redirect = new TextBox { Header = lang.Get("Mail.RedirectUriLabel"), Text = _ctx.Preferences.OAuthRedirectUri };
            var oauth = new Expander
            {
                Header = lang.Get("Mail.AdvancedSignIn"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 8, Children = { clientId, redirect } }
            };
            var host = new TextBox { Header = lang.Get("Mail.ImapServerLabel"), PlaceholderText = "imap.example.edu" };
            var tls = new ComboBox { Header = "TLS", Items = { "Implicit TLS", "STARTTLS" }, SelectedIndex = 0 };
            var port = new NumberBox
            {
                Header = lang.Get("Mail.PortLabel"),
                Minimum = 1,
                Maximum = 65535,
                Value = 993,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                Width = 140
            };
            var password = new PasswordBox { Header = lang.Get("Mail.AppPasswordLabel") };
            var imap = new StackPanel
            {
                Spacing = 12,
                Visibility = Visibility.Collapsed,
                Children =
                {
                    host,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { tls, port } },
                    password
                }
            };
            if (existing is null)
            {
                fields.Children.Add(protocol);
                fields.Children.Add(email);
                fields.Children.Add(oauth);
                fields.Children.Add(imap);
            }
            tls.SelectionChanged += (_, _) =>
            {
                if (port.Value is 993 or 143)
                    port.Value = tls.SelectedIndex == 1 ? 143 : 993;
            };

            UiHelpers.SetAutomation(protocol, "MailProtocol");
            UiHelpers.SetAutomation(email, "MailEmail");
            UiHelpers.SetAutomation(clientId, "MailClientId");
            UiHelpers.SetAutomation(redirect, "MailRedirect");
            UiHelpers.SetAutomation(oauth, "MailOauth");
            UiHelpers.SetAutomation(host, "MailHost");
            UiHelpers.SetAutomation(tls, "MailTls");
            UiHelpers.SetAutomation(port, "MailPort");
            UiHelpers.SetAutomation(password, "MailPassword");
            var filters = new StackPanel { Spacing = 12 };
            filters.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Mail.FilterSyntaxHint"), caption: true, this));
            TextBox RuleField(string label, List<string> values)
            {
                var input = new TextBox
                {
                    Header = label,
                    Text = string.Join(", ", values),
                    MinHeight = 56,
                    MaxHeight = 100,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    IsSpellCheckEnabled = false
                };
                filters.Children.Add(input);
                return input;
            }
            var senderAllow = RuleField(lang.Get("Mail.SenderAllow"), rules.SenderWhitelist);
            var senderBlock = RuleField(lang.Get("Mail.SenderBlock"), rules.SenderBlacklist);
            var subjectAllow = RuleField(lang.Get("Mail.SubjectAllow"), rules.SubjectWhitelist);
            var subjectBlock = RuleField(lang.Get("Mail.SubjectBlock"), rules.SubjectBlacklist);

            UiHelpers.SetAutomation(senderAllow, "MailSenderAllow");
            UiHelpers.SetAutomation(senderBlock, "MailSenderBlock");
            UiHelpers.SetAutomation(subjectAllow, "MailSubjectAllow");
            UiHelpers.SetAutomation(subjectBlock, "MailSubjectBlock");
            if (existing is null)
                fields.Children.Add(new Expander
                {
                    Header = lang.Get("Mail.FilterRulesForMailbox"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = filters
                });
            else fields.Children.Add(filters);

            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = UiHelpers.Theme("SystemFillColorCriticalBrush", this) };
            var progress = new ProgressBar { Visibility = Visibility.Collapsed, IsIndeterminate = true };
            var form = new ScrollViewer
            {
                Content = fields,
                MaxHeight = Math.Clamp(XamlRoot.Size.Height - 285, 150, 520),
                Padding = new Thickness(0, 0, 12, 4)
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = existing?.Email ?? lang.Get("Mail.AddMailboxTitle"),
                Content = new StackPanel
                {
                    Spacing = 8,
                    Width = Math.Clamp(XamlRoot.Size.Width - 120, 220, 460),
                    Children = { form, error, progress }
                },
                PrimaryButtonText = lang.Get("Common.Save"),
                CloseButtonText = lang.Get("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };

            void ChangeProtocol()
            {
                var microsoft = protocol.SelectedIndex == 0;
                oauth.Visibility = microsoft ? Visibility.Visible : Visibility.Collapsed;
                imap.Visibility = microsoft ? Visibility.Collapsed : Visibility.Visible;
                if (existing is null) dialog.PrimaryButtonText = microsoft ? lang.Get("Settings.M365Login") : lang.Get("Common.Save");
                error.Text = string.Empty;
            }
            protocol.SelectionChanged += (_, _) => ChangeProtocol();
            ChangeProtocol();

            var duplicate = lang.Get("Mail.DuplicateError");
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var defer = args.GetDeferral();
                args.Cancel = true;
                form.IsEnabled = false;
                progress.Visibility = Visibility.Visible;
                try
                {
                    error.Text = string.Empty;
                    var filter = new MailPreFilterConfigDto
                    {
                        SenderWhitelist = ParseRules(senderAllow),
                        SenderBlacklist = ParseRules(senderBlock),
                        SubjectWhitelist = ParseRules(subjectAllow),
                        SubjectBlacklist = ParseRules(subjectBlock)
                    };
                    if (existing is not null) await api.SetAccountFilterAsync(existing.Id, filter);
                    else
                    {
                        var address = email.Text.Trim();
                        if (!System.Net.Mail.MailAddress.TryCreate(address, out var parsed) || parsed.Address != address)
                            throw new ArgumentException(lang.Get("Mail.InvalidEmail"));
                        if (_accounts.Any(a => string.Equals(a.Email.Trim(), address, StringComparison.OrdinalIgnoreCase)))
                            throw new ArgumentException(duplicate);
                        if (protocol.SelectedIndex == 0)
                        {
                            if (string.IsNullOrWhiteSpace(clientId.Text))
                                throw new ArgumentException(lang.Get("Mail.InvalidImapFields"));
                            if (!Uri.TryCreate(redirect.Text.Trim(), UriKind.Absolute, out var uri) ||
                                uri.Scheme != "http" || uri.Host != "localhost" || uri.PathAndQuery != "/" ||
                                uri.UserInfo != string.Empty || uri.Fragment != string.Empty || uri.IsDefaultPort)
                                throw new ArgumentException(lang.Get("Mail.InvalidRedirectUri"));
                            await api.ConnectM365OAuthAsync(new()
                            {
                                Email = address,
                                ClientId = clientId.Text.Trim(),
                                RedirectUri = redirect.Text.Trim(),
                                Filter = filter
                            });
                            _ctx.Preferences.ThunderbirdClientId = clientId.Text.Trim();
                            _ctx.Preferences.OAuthRedirectUri = redirect.Text.Trim();
                            _ctx.SavePreferences();
                        }
                        else
                        {
                            var portNum = double.IsFinite(port.Value) ? (int)Math.Round(port.Value) : 0;
                            if (portNum is < 1 or > 65535 || string.IsNullOrWhiteSpace(host.Text) || password.Password.Length == 0)
                                throw new ArgumentException(lang.Get("Mail.InvalidImapFields"));
                            await api.CreateMailAccountAsync(new()
                            {
                                ProviderKind = MailProviderKind.GenericImap,
                                Email = address,
                                Host = host.Text.Trim(),
                                Port = portNum,
                                TlsMode = tls.SelectedIndex == 1 ? ImapTlsMode.StartTls : ImapTlsMode.ImplicitTls,
                                Secret = password.Password,
                                Filter = filter
                            });
                        }
                    }
                    args.Cancel = false;
                }
                catch (Exception ex) { error.Text = ex.Message.Contains("duplicate email address") ? duplicate : ex.Message; }
                finally
                {
                    progress.Visibility = Visibility.Collapsed;
                    form.IsEnabled = true;
                    defer.Complete();
                }
            };
            try
            {
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    await ReloadAsync();
                    _ctx.Notify(lang.Get("Mail.SavedNotice"));
                }
            }
            finally { password.Password = string.Empty; }
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { _editing = false; }
    }
}
