using Scheduler.Client.Modules;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Models;
using Scheduler.Client.Sync;
using Scheduler.Client.Utilities;

namespace Scheduler.App.Views;

public sealed partial class SyncAndConflictsPage : UserControl
{
    public SyncAndConflictsViewModel Vm { get; } = new();

    private readonly AppWindowContext _ctx;
    private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly HashSet<Guid> _resolvingIds = [];
    private DateTimeOffset? _expires;
    private int _reloadVersion;
    private int _pairingVersion;
    private bool _revoking;
    private bool _displayOnly;
    private SyncStatusResponseDto? _lastStatus;
    private List<PairedDeviceInfoDto> _lastDevices = [];
    private List<SyncConflictRecordDto> _lastConflicts = [];

    public SyncAndConflictsPage(AppWindowContext ctx)
    {
        _ctx = ctx;
        InitializeComponent();

        _expiry.Tick += (_, _) => UpdateExpiry();
        _ctx.I18n.LanguageChanged += Localize;
        _ctx.DevicePaired += () =>
        {
            ClearTicket();
            if (IsLoaded) _ = ReloadAsync();
        };
        ActualThemeChanged += (_, _) =>
        {
            if (_lastConflicts.Count > 0) RenderConflicts(_lastConflicts);
        };
        Loaded += (_, _) =>
        {
            if (_expires != null)
            {
                UpdateExpiry();
                if (_expires != null) _expiry.Start();
            }
        };
        Unloaded += (_, _) =>
        {
            ++_pairingVersion;
            _expiry.Stop();
        };
        Localize();
        ApplyModules();
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        Vm.PairingTitle = lang.Get("Sync.PairDevices");
        Vm.DisplayButtonText = lang.Get("Sync.PairDisplay");
        Vm.GenerateButtonText = lang.Get("Sync.GeneratePairing");
        Vm.EndpointsHeader = lang.Get("Sync.LanEndpoints");
        Vm.FingerprintHeader = lang.Get("Sync.Fingerprint");
        Vm.PairedDevicesHeader = lang.Get("Sync.PairedDevices");
        Vm.NoDevicesText = lang.Get("Sync.NoDevices");
        Vm.ConflictsHeader = lang.Get("Sync.Conflicts");
        Vm.NoConflictsText = lang.Get("Sync.NoConflicts");
        UiHelpers.SetAutomation(QrImage, "SyncPairingQrCanvas", lang.Get("Sync.QrCodeAlt"));
        if (_lastStatus is not null)
            Vm.StatusSummary = lang.Format("Sync.StatusSummary", _lastStatus.PairedDevicesCount, _lastStatus.PendingConflicts);
        if (_lastDevices.Count > 0)
            RenderDevices(_lastDevices);
        if (_lastConflicts.Count > 0)
            RenderConflicts(_lastConflicts);
        if (_expires is not null)
            UpdateExpiry();
    }

    public void ApplyModules()
    {
        bool enabled = _ctx.Modules.Enabled(ModuleIds.Tablink);
        DisplayButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled && _displayOnly)
        {
            ++_pairingVersion;
            ClearTicket();
        }
        RenderDevices(_lastDevices);
    }

    private void OnPairingGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 620;
        PairingGrid.ColumnSpacing = narrow ? 0 : 16;
        if (narrow)
        {
            PairQrCol.Width = new GridLength(0);
            Grid.SetRow(QrBorder, 1);
            Grid.SetColumn(QrBorder, 0);
        }
        else
        {
            PairQrCol.Width = GridLength.Auto;
            Grid.SetRow(QrBorder, 0);
            Grid.SetColumn(QrBorder, 1);
        }
    }

    public async Task ReloadAsync()
    {
        if (_ctx.Api is not { } api) return;
        var version = ++_reloadVersion;
        Vm.IsLoading = true;
        try
        {
            var lang = _ctx.I18n;
            var statusTask = api.GetSyncStatusAsync();
            var devicesTask = api.ListPairedDevicesAsync();
            var conflictsTask = api.ListConflictsAsync(pendingOnly: true);
            await Task.WhenAll(statusTask, devicesTask, conflictsTask);
            if (version != _reloadVersion || api != _ctx.Api) return;
            var status = await statusTask;
            _lastStatus = status;
            Vm.StatusSummary = lang.Format("Sync.StatusSummary", status.PairedDevicesCount, status.PendingConflicts);
            ToolTipService.SetToolTip(StatusSummaryText, $"{status.ServerDeviceId} · {status.CurrentCursor}");
            Vm.EndpointsText = status.LanEndpoints.Count > 0 ? string.Join(Environment.NewLine, status.LanEndpoints) : "127.0.0.1";
            Vm.FingerprintText = status.CertFingerprintSha256;

            _lastDevices = await devicesTask;
            RenderDevices(_lastDevices);

            _lastConflicts = await conflictsTask;
            RenderConflicts(_lastConflicts);
        }
        catch (Exception ex) { if (version == _reloadVersion && api == _ctx.Api) _ctx.Notify(ex.Message, true); }
        finally { if (version == _reloadVersion) Vm.IsLoading = false; }
    }

    private void RenderDevices(List<PairedDeviceInfoDto> devices)
    {
        var lang = _ctx.I18n;
        Vm.Devices.Clear();
        bool display = _ctx.Modules.Enabled(ModuleIds.Tablink);
        if (_lastStatus is not null)
        {
            int count = display ? _lastStatus.PairedDevicesCount : devices.Count(d => d.Role != "display" && !d.RevokedAt.HasValue);
            Vm.StatusSummary = lang.Format("Sync.StatusSummary", count, _lastStatus.PendingConflicts);
        }
        foreach (var d in devices)
        {
            if (!display && d.Role == "display") continue;
            var state = lang.Get(d.RevokedAt.HasValue ? "Sync.DeviceRevoked" : "Sync.DeviceActive");
            var role = lang.Get(d.Role == "display" ? "Sync.ReadOnly" : "Sync.TwoWay");
            var seen = d.LastSeenAt.HasValue ? lang.FormatDateTime(d.LastSeenAt.Value) : lang.Get("Common.None");
            Vm.Devices.Add(new PairedDeviceRowVm
            {
                Model = d,
                Summary = $"{d.DeviceName} ({d.DeviceId})  ·  {role}  ·  {state}  ·  {lang.Format("Sync.LastSeen", seen)}",
                RevokeText = lang.Get("Sync.Revoke")
            });
        }
        Vm.HasNoDevices = Vm.Devices.Count == 0;
    }

    private async void OnGeneratePairingClick(object sender, RoutedEventArgs e)
    {
        if (_ctx.Api is not { } api || sender is not Button button || !button.IsEnabled) return;
        if (button == DisplayButton && !_ctx.Modules.Enabled(ModuleIds.Tablink)) return;
        var version = ++_pairingVersion;
        PhoneButton.IsEnabled = DisplayButton.IsEnabled = false;
        ClearTicket();
        _displayOnly = button == DisplayButton;
        try
        {
            var ticket = await api.CreatePairingTicketAsync(_displayOnly);
            if (ticket.Role != (_displayOnly ? "display" : "sync"))
                throw new InvalidOperationException(_ctx.I18n.Get("Sync.InvalidRole"));
            if (version != _pairingVersion || api != _ctx.Api) return;
            Vm.IsQrVisible = false;
            Vm.PairingCodeText = ticket.PairingCode6Digit;
            _expires = ticket.ExpiresAt;
            UpdateExpiry();
            if (_expires is null) return;
            _expiry.Start();
            var payload = JsonSerializer.Serialize(new
            {
                code = ticket.PairingCode6Digit,
                endpoints = ticket.HostEndpoints.Where(ep => !ep.StartsWith("127.", StringComparison.Ordinal)).Take(6),
                role = ticket.Role,
                fp = ticket.CertFingerprintSha256
            });
            if (_displayOnly) Vm.DisplayTicket = payload;
            RenderQrMatrix(payload);
            Vm.IsQrVisible = true;
        }
        catch (Exception ex) { if (version == _pairingVersion && api == _ctx.Api) _ctx.Notify(ex.Message, true); }
        finally { PhoneButton.IsEnabled = DisplayButton.IsEnabled = true; }
    }

    private async void OnRevokeDeviceClick(object sender, RoutedEventArgs e)
    {
        if (_ctx.Api is null || _revoking || XamlRoot is null || sender is not FrameworkElement { Tag: PairedDeviceInfoDto d }) return;
        _revoking = true;
        try
        {
            var action = _ctx.I18n.Get("Sync.Revoke");
            if (!await UiHelpers.ConfirmAsync(this, action, d.DeviceName, action, _ctx.I18n)) return;
            await _ctx.Api.RevokeDeviceAsync(d.DeviceId);
            await ReloadAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { _revoking = false; }
    }

    private void UpdateExpiry()
    {
        var left = _expires.GetValueOrDefault() - DateTimeOffset.UtcNow;
        if (left > TimeSpan.Zero)
        {
            Vm.TicketRoleText = _ctx.I18n.Get(_displayOnly ? "Sync.DisplayGuide" : "Sync.PhoneGuide");
            Vm.ExpiryText = _ctx.I18n.Format("Sync.ExpiresIn", $"{left.Minutes:00}:{left.Seconds:00}");
            return;
        }
        ClearTicket();
        Vm.ExpiryText = _ctx.I18n.Get("Sync.CodeExpired");
    }

    private void ClearTicket()
    {
        _expiry.Stop();
        _expires = null;
        Vm.TicketRoleText = Vm.DisplayTicket = Vm.ExpiryText = string.Empty;
        QrImage.Source = null;
        Vm.IsQrVisible = false;
        Vm.PairingCodeText = string.Empty;
    }

    private void RenderQrMatrix(string payload)
    {
        var matrix = QrMatrixGenerator.Encode(payload);
        var n = matrix.GetLength(0);
        const int quiet = 4;
        const int scale = 4;
        var dim = (n + quiet * 2) * scale;
        var pixels = new byte[dim * dim * 4];
        for (var py = 0; py < dim; py++)
        {
            var my = py / scale - quiet;
            for (var px = 0; px < dim; px++)
            {
                var mx = px / scale - quiet;
                var dark = my >= 0 && my < n && mx >= 0 && mx < n && matrix[my, mx];
                var c = dark ? (byte)0 : (byte)255;
                var idx = (py * dim + px) * 4;
                pixels[idx] = c;
                pixels[idx + 1] = c;
                pixels[idx + 2] = c;
                pixels[idx + 3] = 255;
            }
        }
        var bmp = new WriteableBitmap(dim, dim);
        using (var s = bmp.PixelBuffer.AsStream())
        {
            s.Write(pixels, 0, pixels.Length);
        }
        bmp.Invalidate();
        QrImage.Source = bmp;
    }

    private void RenderConflicts(List<SyncConflictRecordDto> conflicts)
    {
        ConflictsPanel.Children.Clear();
        Vm.HasNoConflicts = conflicts.Count == 0;
        if (conflicts.Count == 0) return;

        foreach (var c in conflicts)
        {
            var card = new Border
            {
                Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
                BorderBrush = UiHelpers.Theme("ConflictCardBorderBrush", this),
                BorderThickness = new Thickness(3, 1, 1, 1),
                CornerRadius = UiHelpers.OverlayRadius,
                Padding = new Thickness(12)
            };
            var sp = new StackPanel { Spacing = 8 };
            sp.Children.Add(new TextBlock
            {
                Text = _ctx.I18n.Format("Sync.ConflictSummary", c.EntityType, c.EntityId, c.WindowsRev, c.AndroidBaseRev, c.DeviceId),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });

            var selections = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var cmp in ConflictJsonMerger.GetFieldComparisons(c))
            {
                selections[cmp.FieldName] = false;
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new TextBlock { Text = cmp.FieldName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

                var winRb = new RadioButton { GroupName = $"{c.ConflictId}_{cmp.FieldName}", Content = new TextBlock { Text = $"Windows  {cmp.WindowsValueJson}", TextWrapping = TextWrapping.Wrap }, IsChecked = true };
                var andRb = new RadioButton { GroupName = $"{c.ConflictId}_{cmp.FieldName}", Content = new TextBlock { Text = $"Android  {cmp.AndroidValueJson}", TextWrapping = TextWrapping.Wrap } };
                UiHelpers.SetAutomation(winRb, $"SyncWindows_{c.ConflictId:N}_{cmp.FieldName}");
                UiHelpers.SetAutomation(andRb, $"SyncAndroid_{c.ConflictId:N}_{cmp.FieldName}");
                winRb.Checked += (_, _) => selections[cmp.FieldName] = false;
                andRb.Checked += (_, _) => selections[cmp.FieldName] = true;
                Grid.SetColumn(winRb, 1);
                Grid.SetColumn(andRb, 2);
                row.Children.Add(winRb);
                row.Children.Add(andRb);
                sp.Children.Add(row);
            }

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var keepWin = new Button { Content = _ctx.I18n.Get("Sync.KeepWindows") };
            var keepAnd = new Button { Content = _ctx.I18n.Get("Sync.KeepAndroid") };
            var mergeBtn = new Button { Content = _ctx.I18n.Get("Sync.ApplyMerge"), Style = UiHelpers.AppStyle("AccentButtonStyle") };

            UiHelpers.SetAutomation(keepWin, $"KeepWindows_{c.ConflictId:N}");
            UiHelpers.SetAutomation(keepAnd, $"KeepAndroid_{c.ConflictId:N}");
            UiHelpers.SetAutomation(mergeBtn, $"Merge_{c.ConflictId:N}");
            keepWin.Click += async (_, _) => await ResolveAsync(c.ConflictId, new KeepWindowsResolution());
            keepAnd.Click += async (_, _) => await ResolveAsync(c.ConflictId, new KeepAndroidResolution());
            mergeBtn.Click += async (_, _) =>
            {
                var merged = ConflictJsonMerger.BuildMergedPayload(c, selections);
                await ResolveAsync(c.ConflictId, new MergedFieldsResolution { MergedPayloadJson = merged });
            };

            btnRow.Children.Add(keepWin);
            btnRow.Children.Add(keepAnd);
            btnRow.Children.Add(mergeBtn);
            sp.Children.Add(btnRow);

            card.Child = sp;
            ConflictsPanel.Children.Add(card);
        }
    }

    private async Task ResolveAsync(Guid conflictId, ConflictResolutionRequestDto req)
    {
        if (_ctx.Api is null || !_resolvingIds.Add(conflictId)) return;
        try
        {
            await _ctx.Api.ResolveConflictAsync(conflictId, req);
            await _ctx.RefreshCacheAsync();
            await ReloadAsync();
            _ctx.Notify(_ctx.I18n.Get("Sync.ResolvedNotice"));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { _resolvingIds.Remove(conflictId); }
    }
}
