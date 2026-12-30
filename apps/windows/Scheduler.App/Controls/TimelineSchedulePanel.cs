using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Scheduler.Client.Layout;
using Windows.Foundation;

namespace Scheduler.App.Controls;

/// <summary>
/// Pure custom-built WinUI 3 layout panel for Day & Week timeline grids.
/// Applies the display lanes calculated for the current zoom and minimum card heights.
/// </summary>
public sealed class TimelineSchedulePanel : Panel
{
    public const double TimeGutterWidth = 58.0;

    public static readonly DependencyProperty ColumnIndexProperty =
        DependencyProperty.RegisterAttached("ColumnIndex", typeof(int), typeof(TimelineSchedulePanel), new PropertyMetadata(0));

    public static readonly DependencyProperty IsDayLayerProperty =
        DependencyProperty.RegisterAttached("IsDayLayer", typeof(bool), typeof(TimelineSchedulePanel), new PropertyMetadata(false));

    public static readonly DependencyProperty IsGridLayerProperty =
        DependencyProperty.RegisterAttached("IsGridLayer", typeof(bool), typeof(TimelineSchedulePanel), new PropertyMetadata(false));

    public static readonly DependencyProperty IsNowLineProperty =
        DependencyProperty.RegisterAttached("IsNowLine", typeof(bool), typeof(TimelineSchedulePanel), new PropertyMetadata(false));

    public static readonly DependencyProperty IsDeadlineCardProperty =
        DependencyProperty.RegisterAttached("IsDeadlineCard", typeof(bool), typeof(TimelineSchedulePanel), new PropertyMetadata(false));

    public static readonly DependencyProperty StartTimeProperty =
        DependencyProperty.RegisterAttached("StartTime", typeof(long), typeof(TimelineSchedulePanel), new PropertyMetadata(new TimeOnly(9, 0).Ticks));

    public static readonly DependencyProperty EndTimeProperty =
        DependencyProperty.RegisterAttached("EndTime", typeof(long), typeof(TimelineSchedulePanel), new PropertyMetadata(new TimeOnly(10, 0).Ticks));

    public static readonly DependencyProperty LaneIndexProperty =
        DependencyProperty.RegisterAttached("LaneIndex", typeof(int), typeof(TimelineSchedulePanel), new PropertyMetadata(0));

    public static readonly DependencyProperty TotalLanesProperty =
        DependencyProperty.RegisterAttached("TotalLanes", typeof(int), typeof(TimelineSchedulePanel), new PropertyMetadata(1));

    internal Canvas TimeRail { get; } = new();

    public static readonly DependencyProperty IsDragSelectionProperty =
        DependencyProperty.RegisterAttached("IsDragSelection", typeof(bool), typeof(TimelineSchedulePanel), new PropertyMetadata(false));

    public static readonly DependencyProperty DragTopProperty =
        DependencyProperty.RegisterAttached("DragTop", typeof(double), typeof(TimelineSchedulePanel), new PropertyMetadata(0.0));

    public static readonly DependencyProperty DragHeightProperty =
        DependencyProperty.RegisterAttached("DragHeight", typeof(double), typeof(TimelineSchedulePanel), new PropertyMetadata(0.0));

    public static void SetColumnIndex(UIElement el, int value) => el.SetValue(ColumnIndexProperty, value);
    public static int GetColumnIndex(UIElement el) => (int)el.GetValue(ColumnIndexProperty);
    public static void SetIsGridLayer(UIElement el, bool value) => el.SetValue(IsGridLayerProperty, value);
    public static bool GetIsGridLayer(UIElement el) => (bool)el.GetValue(IsGridLayerProperty);
    public static void SetIsNowLine(UIElement el, bool value) => el.SetValue(IsNowLineProperty, value);
    public static bool GetIsNowLine(UIElement el) => (bool)el.GetValue(IsNowLineProperty);
    public static void SetIsDeadlineCard(UIElement el, bool value) => el.SetValue(IsDeadlineCardProperty, value);
    public static bool GetIsDeadlineCard(UIElement el) => (bool)el.GetValue(IsDeadlineCardProperty);
    public static void SetStartTime(UIElement el, TimeOnly value) => el.SetValue(StartTimeProperty, value.Ticks);
    public static TimeOnly GetStartTime(UIElement el) => new((long)el.GetValue(StartTimeProperty));
    public static void SetEndTime(UIElement el, TimeOnly value) => el.SetValue(EndTimeProperty, value.Ticks);
    public static TimeOnly GetEndTime(UIElement el) => new((long)el.GetValue(EndTimeProperty));
    public static void SetLaneIndex(UIElement el, int value) => el.SetValue(LaneIndexProperty, value);
    public static int GetLaneIndex(UIElement el) => (int)el.GetValue(LaneIndexProperty);
    public static void SetTotalLanes(UIElement el, int value) => el.SetValue(TotalLanesProperty, value);
    public static int GetTotalLanes(UIElement el) => (int)el.GetValue(TotalLanesProperty);
    public static void SetIsDragSelection(UIElement el, bool value) => el.SetValue(IsDragSelectionProperty, value);
    public static bool GetIsDragSelection(UIElement el) => (bool)el.GetValue(IsDragSelectionProperty);
    public static void SetDragTop(UIElement el, double value) => el.SetValue(DragTopProperty, value);
    public static double GetDragTop(UIElement el) => (double)el.GetValue(DragTopProperty);
    public static void SetDragHeight(UIElement el, double value) => el.SetValue(DragHeightProperty, value);
    public static double GetDragHeight(UIElement el) => (double)el.GetValue(DragHeightProperty);

    public int DayColumnCount { get; set; } = 7;

    public TimelineWindow WindowSpec { get; set; } = new(
        VisibleStartHour: 8,
        VisibleEndHour: 22,
        ActiveStartHour: 8,
        ActiveEndHour: 22,
        HasEarlyOverflow: false,
        HasLateOverflow: false,
        PixelsPerHour: TimelineLayoutCalculator.DefaultPixelsPerHour);

    public double CurrentTimeY { get; set; }
    public bool ShowNowLine { get; set; }
    public int NowColumnIndex { get; set; }

    public int ResolveColumnAtX(double x, double totalWidth)
    {
        var cols = Math.Max(1, DayColumnCount);
        var usable = Math.Max(1.0, totalWidth - TimeGutterWidth);
        if (x < TimeGutterWidth) return -1;
        var idx = (int)((x - TimeGutterWidth) / (usable / cols));
        return Math.Clamp(idx, 0, cols - 1);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 900.0 : Math.Max(320.0, availableSize.Width);
        var height = WindowSpec.TotalHeight + 68.0;
        var cols = Math.Max(1, DayColumnCount);
        var colWidth = TimelineLayoutCalculator.ComputeDayColumnWidth(width, cols, TimeGutterWidth);

        foreach (var child in Children)
        {
            if ((bool)child.GetValue(IsDayLayerProperty))
            {
                child.Measure(new Size(colWidth, WindowSpec.TotalHeight));
            }
            else if (GetIsGridLayer(child))
            {
                child.Measure(new Size(width, 28.0));
            }
            else if (child == TimeRail)
            {
                child.Measure(new Size(TimeGutterWidth, WindowSpec.TotalHeight));
            }
            else if (GetIsNowLine(child))
            {
                child.Measure(new Size(colWidth, 12.0));
            }
            else if (GetIsDragSelection(child))
            {
                child.Measure(new Size(colWidth, Math.Max(4.0, GetDragHeight(child))));
            }
            else
            {
                var rect = TimelineLayoutCalculator.ComputeCardRect(
                    GetStartTime(child),
                    GetEndTime(child),
                    GetLaneIndex(child),
                    GetTotalLanes(child),
                    0,
                    colWidth,
                    WindowSpec, minimumHeight: MinimumHeightFor(child));
                child.Measure(new Size(rect.Width, rect.Height));
            }
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = Math.Max(320.0, finalSize.Width);
        var cols = Math.Max(1, DayColumnCount);
        var colWidth = TimelineLayoutCalculator.ComputeDayColumnWidth(width, cols, TimeGutterWidth);

        foreach (var child in Children)
        {
            if ((bool)child.GetValue(IsDayLayerProperty))
            {
                var x = TimeGutterWidth + GetColumnIndex(child) * colWidth;
                child.Arrange(new Rect(x, 0, colWidth, WindowSpec.TotalHeight));
            }
            else if (GetIsGridLayer(child))
            {
                var y = GetDragTop(child) * WindowSpec.PixelsPerHour;
                child.Arrange(new Rect(TimeGutterWidth, y, width - TimeGutterWidth, 1));
            }
            else if (child == TimeRail)
            {
                for (var h = 0; h < TimeRail.Children.Count; h++)
                    Canvas.SetTop(TimeRail.Children[h], Math.Max(0, h * WindowSpec.PixelsPerHour - 8.0));
                child.Arrange(new Rect(0, 0, TimeGutterWidth, WindowSpec.TotalHeight));
            }
            else if (GetIsNowLine(child))
            {
                if (ShowNowLine && NowColumnIndex >= 0 && NowColumnIndex < cols)
                {
                    var x = TimeGutterWidth + NowColumnIndex * colWidth;
                    child.Arrange(new Rect(x - 4.0, CurrentTimeY - 5.0, colWidth + 4.0, 10.0));
                }
                else
                {
                    child.Arrange(new Rect(-1000, -1000, 0, 0));
                }
            }
            else if (GetIsDragSelection(child))
            {
                var col = Math.Clamp(GetColumnIndex(child), 0, cols - 1);
                var x = TimeGutterWidth + col * colWidth + 2.0;
                child.Arrange(new Rect(x, GetDragTop(child), Math.Max(8.0, colWidth - 4.0), Math.Max(4.0, GetDragHeight(child))));
            }
            else
            {
                var col = Math.Clamp(GetColumnIndex(child), 0, cols - 1);
                var colX = TimeGutterWidth + col * colWidth;
                var rect = TimelineLayoutCalculator.ComputeCardRect(
                    GetStartTime(child),
                    GetEndTime(child),
                    GetLaneIndex(child),
                    GetTotalLanes(child),
                    colX,
                    colWidth,
                    WindowSpec, minimumHeight: MinimumHeightFor(child));
                child.Arrange(new Rect(rect.X, rect.Y, rect.Width, rect.Height));
            }
        }

        return new Size(width, WindowSpec.TotalHeight + 68.0);
    }

    private static double MinimumHeightFor(UIElement child) => GetIsDeadlineCard(child)
        ? TimelineLayoutCalculator.MinimumDeadlineHeight
        : TimelineLayoutCalculator.MinimumEventHeight;
}
