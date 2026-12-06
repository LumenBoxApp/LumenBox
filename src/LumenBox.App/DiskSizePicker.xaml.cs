using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LumenBox.App;

/// <summary>
/// Picks a disk size in GB, in steps of 1: slider (with the keyboard arrows it moves 1 GB at a time),
/// the exact number typed by hand and ±1 GB buttons.
/// </summary>
public partial class DiskSizePicker : UserControl
{
    private bool _sync;

    public DiskSizePicker()
    {
        InitializeComponent();
        SetRange(64, 2048, 256);
    }

    public event EventHandler? ValueChanged;

    public int Value => (int)Slider.Value;

    public void SetRange(int min, int max, int value)
    {
        _sync = true;
        Slider.Minimum = min;
        Slider.Maximum = Math.Max(min, max);
        Slider.Value = Math.Clamp(value, min, Math.Max(min, max));
        _sync = false;
        MinText.Text = Format(min);
        MaxText.Text = Format(max);
        Box.Text = Value.ToString();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string Format(int gb) => gb >= 1024 && gb % 1024 == 0 ? L.T("{0} TB", gb / 1024) : L.T("{0} GB", gb);

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || Box is null) return;
        Box.Text = Value.ToString();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Down_Click(object sender, RoutedEventArgs e) => Slider.Value = Math.Max(Slider.Minimum, Slider.Value - 1);
    private void Up_Click(object sender, RoutedEventArgs e) => Slider.Value = Math.Min(Slider.Maximum, Slider.Value + 1);

    private void Box_PreviewTextInput(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsDigit);

    private void Commit()
    {
        if (int.TryParse(Box.Text, out var v)) Slider.Value = Math.Clamp(v, Slider.Minimum, Slider.Maximum);
        Box.Text = Value.ToString();   // out of range or empty: back to the valid value
    }

    private void Box_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => Commit();

    private void Box_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Commit(); Box.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Up) { Commit(); Up_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Down) { Commit(); Down_Click(sender, e); e.Handled = true; }
    }

    /// <summary>If a typed number was left unconfirmed, it applies it (when the window's button is pressed).</summary>
    public void CommitPending() => Commit();
}
