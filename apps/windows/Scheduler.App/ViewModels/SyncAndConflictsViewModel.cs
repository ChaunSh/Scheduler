using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Scheduler.Client.Models;

namespace Scheduler.App.ViewModels;

public sealed class PairedDeviceRowVm
{
    public required PairedDeviceInfoDto Model { get; init; }
    public required string Summary { get; init; }
    public bool CanRevoke => !Model.RevokedAt.HasValue;
    public required string RevokeText { get; init; }
    public string RevokeAutomationId => $"RevokeDevice_{DeviceId}";
    public string DeviceId => Model.DeviceId;
}

public sealed partial class SyncAndConflictsViewModel : ObservableObject
{
    public ObservableCollection<PairedDeviceRowVm> Devices { get; } = [];

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool HasNoDevices { get; set; }
    [ObservableProperty] public partial bool HasNoConflicts { get; set; }
    [ObservableProperty] public partial string PairingTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusSummary { get; set; } = string.Empty;
    [ObservableProperty] public partial string EndpointsHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string EndpointsText { get; set; } = string.Empty;
    [ObservableProperty] public partial string FingerprintHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string FingerprintText { get; set; } = string.Empty;
    [ObservableProperty] public partial string GenerateButtonText { get; set; } = string.Empty;
    [ObservableProperty] public partial string DisplayButtonText { get; set; } = string.Empty;
    [ObservableProperty] public partial string TicketRoleText { get; set; } = string.Empty;
    [ObservableProperty] public partial string DisplayTicket { get; set; } = string.Empty;
    [ObservableProperty] public partial string PairingCodeText { get; set; } = string.Empty;
    [ObservableProperty] public partial string ExpiryText { get; set; } = string.Empty;
    [ObservableProperty] public partial string PairedDevicesHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string NoDevicesText { get; set; } = string.Empty;
    [ObservableProperty] public partial string ConflictsHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string NoConflictsText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsQrVisible { get; set; }
}
