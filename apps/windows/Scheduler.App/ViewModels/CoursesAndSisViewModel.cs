using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Scheduler.Client.Models;

namespace Scheduler.App.ViewModels;

public sealed class SemesterRowVm
{
    public required SemesterDto Model { get; init; }
    public Guid Id => Model.Id;
    public required string Name { get; init; }
    public required string DateRange { get; init; }
    public required string EditTooltip { get; init; }
    public required string DeleteTooltip { get; init; }
    public string EditMenuId => $"SemesterEditMenu_{Id:N}";
    public string EditButtonId => $"SemesterEditButton_{Id:N}";
    public string DeleteMenuId => $"SemesterDeleteMenu_{Id:N}";
    public string DeleteButtonId => $"SemesterDeleteButton_{Id:N}";
    public string AutomationId => $"SemesterItem_{Id:N}";
}

public sealed class CourseRowVm
{
    public required CourseDto Model { get; init; }
    public required string Heading { get; init; }
    public required string Instructor { get; init; }
    public bool HasInstructor => !string.IsNullOrWhiteSpace(Instructor);
    public required string SlotsSummary { get; init; }
    public string? ColorHex => Model.ColorHex;
    public string AutomationId => $"CourseItem_{Model.Id:N}";
}

public sealed partial class CoursesAndSisViewModel : ObservableObject
{
    public ObservableCollection<SemesterRowVm> Semesters { get; } = [];
    public RefreshableCollection<CourseRowVm> Courses { get; } = [];

    [ObservableProperty] public partial string SearchPlaceholder { get; set; } = string.Empty;
    [ObservableProperty] public partial string ResetLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial bool ShowClearSearch { get; set; }
    [ObservableProperty] public partial string TermsHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string SelectedTermTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string SisImportLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string ManualImportLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string PdfTabLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsCoursesEmpty { get; set; }
    [ObservableProperty] public partial string EmptyCoursesMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial bool ShowEmptyImport { get; set; }
    [ObservableProperty] public partial bool HasSelectedTerm { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsBackVisible { get; set; }
}
