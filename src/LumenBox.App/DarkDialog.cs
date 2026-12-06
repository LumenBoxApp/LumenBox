using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace LumenBox.App;

/// <summary>Confirmation or warning dialog in the app's style (instead of the white Windows MessageBox).</summary>
static class DarkDialog
{
    /// <summary>Returns true if the main button is pressed.</summary>
    /// <param name="typeToConfirm">If given, the main button only enables after typing this text (for what can't be undone).</param>
    public static bool Show(Window owner, string title, string message, string okText, string? cancelText = null, bool danger = false, string? typeToConfirm = null)
    {
        var res = Application.Current.Resources;
        var w = new Window
        {
            Title = title,
            Owner = owner,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (Brush)res["Bg"],
            FontFamily = (FontFamily)res["UiFont"],
            Icon = owner.Icon,
            UseLayoutRounding = true,
        };
        w.SourceInitialized += (_, _) => DarkTitleBar.Apply(w);

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)res["Muted"], Margin = new Thickness(0, 0, 0, 22) });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = okText, IsDefault = cancelText is null, Style = (Style)res[danger ? "DangerButton" : "PrimaryButton"] };
        if (typeToConfirm is not null)
        {
            panel.Children.Add(new TextBlock { Text = L.T("TYPE “{0}” TO CONFIRM", typeToConfirm), Style = (Style)res["Label"] });
            var box = new TextBox { Style = (Style)res["Field"], Margin = new Thickness(0, 6, 0, 20) };
            AutomationProperties.SetName(box, L.T("Confirmation"));
            ok.IsEnabled = false;
            box.TextChanged += (_, _) => ok.IsEnabled = box.Text.Trim() == typeToConfirm;
            panel.Children.Add(box);
            w.Loaded += (_, _) => box.Focus();
        }
        ok.Click += (_, _) => { w.DialogResult = true; };
        buttons.Children.Add(ok);
        if (cancelText is not null)
        {
            var cancel = new Button { Content = cancelText, IsCancel = true, IsDefault = true, Style = (Style)res["BaseButton"], Margin = new Thickness(0) };
            buttons.Children.Add(cancel);
        }
        else ok.Margin = new Thickness(0);
        panel.Children.Add(buttons);
        w.Content = panel;
        return w.ShowDialog() == true;
    }

    /// <summary>Asks for a text. Returns what was typed (trimmed) or null if cancelled.</summary>
    public static string? Prompt(Window owner, string title, string message, string label, string initial, string okText, int maxLength = 40)
    {
        var res = Application.Current.Resources;
        var w = new Window
        {
            Title = title,
            Owner = owner,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (Brush)res["Bg"],
            FontFamily = (FontFamily)res["UiFont"],
            Icon = owner.Icon,
            UseLayoutRounding = true,
        };
        w.SourceInitialized += (_, _) => DarkTitleBar.Apply(w);

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)res["Muted"], Margin = new Thickness(0, 0, 0, 16) });
        panel.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), Style = (Style)res["Label"] });
        var box = new TextBox { Style = (Style)res["Field"], Margin = new Thickness(0, 6, 0, 20), Text = initial, MaxLength = maxLength };
        AutomationProperties.SetName(box, label);
        panel.Children.Add(box);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = okText, IsDefault = true, Style = (Style)res["PrimaryButton"] };
        ok.Click += (_, _) => { w.DialogResult = true; };
        var cancel = new Button { Content = L.T("Cancel"), IsCancel = true, Style = (Style)res["BaseButton"], Margin = new Thickness(0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? string.Join(' ', box.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : null;
    }
}
