using System.Text;
using System.Windows;
using Haul.Core.App;
using Microsoft.Win32;

namespace Haul.App;

public partial class BatchWindow
{
    /// <summary>
    /// "Export list…": saves downloads as a Haul list (.json: link, name, folder, queue, category — for moving a queue
    /// to another PC), plain text (links only, or with names and folders), or an IDM export file (.ef2).
    /// Cookies are never written.
    /// </summary>
    public static void ExportList(Window? owner, IReadOnlyCollection<DownloadItem> items)
    {
        if (items.Count == 0)
        {
            Say(owner, "There are no downloads to export. Select some in the list first, or choose a queue that has downloads.", MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = $"Export {items.Count:N0} download{(items.Count == 1 ? "" : "s")}",
            FileName = $"Haul links {DateTime.Now:yyyy-MM-dd}",
            Filter = "Haul list, to open in Haul on another PC (*.json)|*.json|" +
                     "Text, one link per line (*.txt)|*.txt|" +
                     "Text with names and folders (*.txt)|*.txt|" +
                     "IDM export file (*.ef2)|*.ef2",
            AddExtension = true,
        };
        if (dialog.ShowDialog(owner) != true) return;
        var entries = LinkLists.FromItems(items, App.Current.Settings.Current);
        string text = dialog.FilterIndex switch
        {
            1 => LinkLists.ToJson(entries),
            3 => LinkLists.ToText(entries, withDetails: true),
            4 => LinkLists.ToEf2(entries.Where(e => e.Kind != "video")),
            _ => LinkLists.ToText(entries),
        };
        try
        {
            File.WriteAllText(dialog.FileName, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            Say(owner, $"Haul couldn't save the list.\n\n{ex.Message}", MessageBoxImage.Warning);
        }
    }

    static void Say(Window? owner, string text, MessageBoxImage icon)
    {
        if (owner is not null) MessageBox.Show(owner, text, "Haul", MessageBoxButton.OK, icon);
        else MessageBox.Show(text, "Haul", MessageBoxButton.OK, icon);
    }

    /// <summary>"Import list…": asks for a list file and shows it in the batch window, ready to add.</summary>
    public static void ImportList(Window? owner)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import a list of links",
            Filter = "Link lists (*.txt;*.json;*.ef2)|*.txt;*.json;*.ef2|Text files (*.txt)|*.txt|Haul lists (*.json)|*.json|IDM export files (*.ef2)|*.ef2|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(owner) != true) return;
        new BatchWindow(dialog.FileName) { Owner = owner }.Show();
    }
}
