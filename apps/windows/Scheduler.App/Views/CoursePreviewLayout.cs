using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Scheduler.App.Views;

// Reflow an existing editor without detaching its focused control or losing its draft.
internal static class CoursePreviewLayout
{
    internal readonly record struct Field(FrameworkElement Element, double Weight, int Row, int Column, int Span = 1);

    public static Grid Row(double threshold, double[] compactWeights, params Field[] fields)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        var weights = fields.Select(f => f.Weight).ToArray();
        foreach (var field in fields) grid.Children.Add(field.Element);
        bool? compact = null;
        void Arrange(bool narrow)
        {
            if (narrow == compact) return;
            compact = narrow;
            grid.ColumnDefinitions.Clear();
            foreach (double weight in narrow ? compactWeights : weights)
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = weight == 0 ? GridLength.Auto : new GridLength(weight, GridUnitType.Star)
                });
            grid.RowDefinitions.Clear();
            grid.RowSpacing = narrow ? 8 : 0;
            int rows = narrow ? 1 + fields.Max(f => f.Row) : 1;
            for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                Grid.SetColumn(field.Element, narrow ? field.Column : i);
                Grid.SetColumnSpan(field.Element, narrow ? field.Span : 1);
                Grid.SetRow(field.Element, narrow ? field.Row : 0);
            }
        }
        Arrange(false);
        grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width < threshold);
        return grid;
    }
}
