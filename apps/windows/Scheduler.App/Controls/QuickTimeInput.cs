using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Scheduler.App.Helpers;
using Scheduler.Client.Validation;
using Windows.System;

namespace Scheduler.App.Controls;

internal sealed class QuickTimeInput : UserControl
{
    private readonly TextBlock _headerBlock = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBox _box = new() { PlaceholderText = "HH:mm" };
    private readonly Button _clockButton = UiHelpers.IconButton("\uE823", 13);
    private bool _formatting;
    private TimeOnly? _selectedTime;

    public string? Header
    {
        get => _headerBlock.Text;
        set
        {
            _headerBlock.Text = value ?? string.Empty;
            _headerBlock.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public TimeOnly? SelectedTime
    {
        get => _selectedTime;
        set
        {
            _formatting = true;
            try { _box.Text = ScheduleFormValidator.FormatTimeInput(value); }
            finally { _formatting = false; }
            if (value == _selectedTime) return;
            _selectedTime = value;
            TimeChanged?.Invoke(value);
        }
    }

    public event Action<TimeOnly?>? TimeChanged;
    public event Action? TimeEdited;

    public QuickTimeInput(string? header = null, TimeOnly? initial = null, string? pickTooltip = null)
    {
        Header = header;
        SelectedTime = initial;

        _clockButton.Padding = new Thickness(7, 6, 7, 6);
        _clockButton.VerticalAlignment = VerticalAlignment.Stretch;
        if (!string.IsNullOrWhiteSpace(pickTooltip))
            ToolTipService.SetToolTip(_clockButton, pickTooltip);

        // TextChanging is synchronous. A deferred TextChanged can mistake a duration preset for manual input.
        _box.TextChanging += (_, _) =>
        {
            if (_formatting) return;
            var parsed = ScheduleFormValidator.TryParseFlexibleTime(_box.Text, out var t) ? t : (TimeOnly?)null;
            if (parsed != _selectedTime)
            {
                _selectedTime = parsed;
                TimeEdited?.Invoke();
                TimeChanged?.Invoke(_selectedTime);
            }
        };

        void CommitText()
        {
            if (_selectedTime is { } time) SelectedTime = time;
        }

        _box.LostFocus += (_, _) => CommitText();
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) CommitText();
        };

        _clockButton.Click += (_, _) =>
        {
            var flyout = new TimePickerFlyout
            {
                ClockIdentifier = "24HourClock",
                Time = (_selectedTime ?? new TimeOnly(9, 0)).ToTimeSpan()
            };
            flyout.TimePicked += (_, args) =>
            {
                TimeEdited?.Invoke();
                SelectedTime = TimeOnly.FromTimeSpan(args.NewTime);
            };
            flyout.ShowAt(_clockButton);
        };

        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(_box);
        Grid.SetColumn(_clockButton, 1);
        row.Children.Add(_clockButton);

        Content = new StackPanel
        {
            Spacing = 4,
            Children = { _headerBlock, row }
        };
    }

    public void SetAutomation(string idPrefix, string label, string? pickLabel = null)
    {
        UiHelpers.SetAutomation(_box, idPrefix, label);
        UiHelpers.SetAutomation(_clockButton, $"{idPrefix}_Pick", pickLabel ?? label, alsoToolTip: true);
    }

    public void FocusInput() => _box.Focus(FocusState.Programmatic);
}
