using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Haul.App;

/// <summary>Opening files and folders, and small helpers for windows built in code.</summary>
public static class Shell
{
    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { MessageBox.Show($"Couldn't open \"{Path.GetFileName(path)}\".\n\n{e.Message}", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    /// <summary>Opens Explorer with the file selected (or the folder, if the file is gone).</summary>
    public static void ShowInFolder(string? file, string? folder = null)
    {
        try
        {
            if (file is not null && File.Exists(file))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = false })?.Dispose();
            else if ((folder ?? Path.GetDirectoryName(file)) is { } dir && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception) { }
    }

    public static Button Button(string text, Action click, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button { Content = text, MinWidth = 90, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0), IsDefault = isDefault, IsCancel = isCancel };
        b.Click += (_, _) => click();
        return b;
    }

    public static TextBlock Text(string text, double size = 13, bool bold = false, bool subtle = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        if (subtle) t.SetResourceReference(TextBlock.ForegroundProperty, "SubtleFg");
        return t;
    }

    public static StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }
}
