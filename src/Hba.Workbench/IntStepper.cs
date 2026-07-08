using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Hba.Workbench;

// A compact integer stepper laid out as [down] [textbox] [up] - the value sits BETWEEN the
// buttons. Flat buttons (no stuck spinner highlight); type a value or use the buttons / arrow
// keys. Theme-aware via DynamicResource.
public sealed class IntStepper : Border
{
    private readonly TextBox _text = new();
    private readonly int _min;
    private readonly int _max;
    private int _value;

    public event Action? ValueChanged;

    public IntStepper(int min, int max)
    {
        _min = min;
        _max = max;

        Dyn(this, BorderBrushProperty, "HbaBorderBrush");
        Dyn(this, BackgroundProperty, "HbaChromeBrush");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(3);
        Height = 26;
        MinWidth = 88;

        _text.Text = "0";
        _text.BorderThickness = new Thickness(0);
        _text.Background = Brushes.Transparent;
        _text.Padding = new Thickness(2, 0);
        _text.MinHeight = 0;
        _text.FontSize = 12;
        _text.TextAlignment = TextAlignment.Center;
        _text.VerticalContentAlignment = VerticalAlignment.Center;
        Dyn(_text, TextBox.ForegroundProperty, "HbaTextBrush");
        _text.LostFocus += (_, _) => Commit();
        _text.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Up) { Step(1); e.Handled = true; }
            else if (e.Key == Key.Down) { Step(-1); e.Handled = true; }
        };

        var down = StepButton("M0,0 L4,4 L8,0", () => Step(-1)); // chevron down (decrement)
        var up = StepButton("M0,4 L4,0 L8,4", () => Step(1));    // chevron up (increment)

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(down);
        _text[Grid.ColumnProperty] = 1;
        grid.Children.Add(_text);
        up[Grid.ColumnProperty] = 2;
        grid.Children.Add(up);
        Child = grid;
    }

    public int Value
    {
        get => _value;
        set => Set(value, fire: false);
    }

    private void Set(int v, bool fire)
    {
        v = Math.Clamp(v, _min, _max);
        _value = v;
        _text.Text = v.ToString();
        if (fire)
        {
            ValueChanged?.Invoke();
        }
    }

    private void Step(int delta) => Set(_value + delta, fire: true);

    private void Commit()
    {
        if (int.TryParse(_text.Text, out int v))
        {
            Set(v, fire: true);
        }
        else
        {
            Set(_value, fire: false);
        }
    }

    private RepeatButton StepButton(string chevron, Action action)
    {
        var glyph = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(chevron), StrokeThickness = 1.2, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
        Dyn(glyph, Avalonia.Controls.Shapes.Path.StrokeProperty, "HbaMutedBrush");
        var btn = new RepeatButton
        {
            Content = glyph,
            Width = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        btn.Classes.Add("flat");
        btn.Click += (_, _) => action();
        return btn;
    }

    private static void Dyn(Control target, AvaloniaProperty property, string key)
        => target[!property] = new DynamicResourceExtension(key);
}
