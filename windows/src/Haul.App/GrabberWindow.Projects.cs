using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Haul.Core;
using Haul.Core.App;
using Haul.Core.Grabber;

namespace Haul.App;

/// <summary>An entry in the project drop-down.</summary>
public sealed record GrabberProjectChoice(string Label, GrabberProject? Project)
{
    public override string ToString() => Label;   // for screen readers
}

/// <summary>Saved grabber projects in the Grabber window: open, save, save as, rename, delete, schedule.</summary>
public partial class GrabberWindow
{
    readonly GrabberProjects _projects = GrabberProjects.Default;
    GrabberProject? _project;
    bool _loadingProject;
    readonly CheckBox[] _dayBoxes = new CheckBox[7];

    void InitProjects(string? projectId)
    {
        ScheduleKindBox.Items.Add(new Choice("Off", GrabberScheduleKind.Off));
        ScheduleKindBox.Items.Add(new Choice("Every day", GrabberScheduleKind.Daily));
        ScheduleKindBox.Items.Add(new Choice("On chosen days", GrabberScheduleKind.Weekly));
        ScheduleKindBox.Items.Add(new Choice("Every few hours", GrabberScheduleKind.EveryHours));
        ScheduleKindBox.SelectedIndex = 0;
        var culture = CultureInfo.CurrentCulture.DateTimeFormat;
        for (int i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)culture.FirstDayOfWeek + i) % 7);
            var box = new CheckBox { Content = culture.GetAbbreviatedDayName(day), Tag = day, Margin = new Thickness(0, 0, 12, 0) };
            _dayBoxes[i] = box;
            ScheduleDaysPanel.Children.Add(box);
        }
        ScheduleKind_Changed(null, null);
        ReloadProjects(projectId);
    }

    void ReloadProjects(string? selectId)
    {
        _loadingProject = true;
        ProjectBox.Items.Clear();
        ProjectBox.Items.Add(new GrabberProjectChoice("(new, not saved)", null));
        foreach (var p in _projects.List())
            ProjectBox.Items.Add(new GrabberProjectChoice(p.Schedule.Kind == GrabberScheduleKind.Off ? p.Name : p.Name + "   ⏰", p));
        ProjectBox.SelectedItem = ProjectBox.Items.OfType<GrabberProjectChoice>().FirstOrDefault(c => c.Project?.Id == selectId) ?? ProjectBox.Items[0];
        _loadingProject = false;
        _project = (ProjectBox.SelectedItem as GrabberProjectChoice)?.Project;
        if (_project is not null) Apply(_project);
        ShowProjectInfo();
    }

    void ProjectBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProject || ProjectBox.SelectedItem is not GrabberProjectChoice choice) return;
        _project = choice.Project is { } p ? _projects.Get(p.Id) ?? p : null;
        if (_project is not null) Apply(_project);
        ShowProjectInfo();
        if (_step != 3) ShowStep(1);
    }

    void ShowProjectInfo()
    {
        if (_project is not { } p) { ProjectInfo.Text = "Choices aren't saved. Save them as a project to run the same grab again later or on a schedule."; return; }
        var parts = new List<string>();
        parts.Add(p.LastRun is { } last ? $"Last run {last.LocalDateTime:g}: {p.LastResult}" : "Not run yet.");
        if (p.NextRun() is { } next) parts.Add($"Next run {next.LocalDateTime:g}.");
        if (p.Seen.Count > 0) parts.Add($"{Shell.Count(p.Seen.Count, "file")} already found.");
        ProjectInfo.Text = string.Join("  ", parts);
    }

    void ScheduleKind_Changed(object? sender, SelectionChangedEventArgs? e)
    {
        var kind = (ScheduleKindBox.SelectedItem as Choice)?.Value as GrabberScheduleKind? ?? GrabberScheduleKind.Off;
        bool timed = kind is GrabberScheduleKind.Daily or GrabberScheduleKind.Weekly;
        ScheduleAtLabel.Visibility = ScheduleTimeBox.Visibility = timed ? Visibility.Visible : Visibility.Collapsed;
        ScheduleHoursLabel.Visibility = ScheduleHoursBox.Visibility = kind == GrabberScheduleKind.EveryHours ? Visibility.Visible : Visibility.Collapsed;
        ScheduleDaysPanel.Visibility = kind == GrabberScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
        ScheduleStartBox.IsEnabled = kind != GrabberScheduleKind.Off;
    }

    // MARK: Project ↔ controls

    /// <summary>Fills every control from a project.</summary>
    void Apply(GrabberProject p)
    {
        UrlBox.Text = p.StartUrl;
        DepthBox.SelectedItem = DepthBox.Items.OfType<Choice>().FirstOrDefault(c => (int?)c.Value == p.Depth) ?? DepthBox.Items[^1];
        SameFolderBox.IsChecked = p.Scope == GrabberScope.SameFolder;
        SameSiteBox.IsChecked = p.Scope != GrabberScope.SameFolder;
        ExternalBox.IsChecked = p.ExternalPagesOneLevel;
        OtherSiteFilesBox.IsChecked = p.FilesFromOtherSites;
        RobotsBox.IsChecked = p.RespectRobots;

        var ext = new HashSet<string>(p.Extensions, StringComparer.OrdinalIgnoreCase);
        bool Take(CheckBox box, string[] preset)
        {
            bool all = preset.All(ext.Contains);
            box.IsChecked = all;
            if (all) ext.ExceptWith(preset);
            return all;
        }
        Take(ImagesBox, FileTypes.Images); Take(AudioBox, FileTypes.Audio); Take(VideoBox, FileTypes.Video);
        Take(DocsBox, FileTypes.Documents); Take(ArchivesBox, FileTypes.Archives); Take(ProgramsBox, FileTypes.Programs);
        CustomExtBox.Text = string.Join(", ", ext.Order(StringComparer.Ordinal));
        MinSizeBox.Text = p.MinSize is { } min ? SizeText(min) : "";
        MaxSizeBox.Text = p.MaxSize is { } max ? SizeText(max) : "";
        SizesBox.IsChecked = p.LookUpSizes;
        IncludeBox.Text = string.Join(", ", p.Include);
        ExcludeBox.Text = string.Join(", ", p.Exclude);
        MaxPagesBox.Text = p.MaxPages.ToString(CultureInfo.InvariantCulture);
        MaxFilesBox.Text = p.MaxFiles.ToString(CultureInfo.InvariantCulture);
        ParallelBox.SelectedItem = ParallelBox.Items.OfType<Choice>().FirstOrDefault(c => (int?)c.Value == p.Parallel) ?? ParallelBox.Items[2];
        DelayBox.SelectedItem = DelayBox.Items.OfType<Choice>().OrderBy(c => Math.Abs(((int?)c.Value ?? 0) - p.PerHostDelayMs)).First();

        FolderBox.Text = p.Folder ?? "";
        CategoryBox.SelectedItem = CategoryBox.Items.OfType<Choice>().FirstOrDefault(c => (string?)c.Value == p.Category) ?? CategoryBox.Items[0];
        QueueBox.SelectedItem = _app.Settings.Current.Queues.FirstOrDefault(q => q.Id == p.QueueId) ?? _app.Settings.Current.Queues.FirstOrDefault();

        ScheduleKindBox.SelectedItem = ScheduleKindBox.Items.OfType<Choice>().First(c => (GrabberScheduleKind?)c.Value == p.Schedule.Kind);
        ScheduleTimeBox.Text = p.Schedule.Time.ToString("HH:mm", CultureInfo.InvariantCulture);
        ScheduleHoursBox.Text = p.Schedule.Hours.ToString(CultureInfo.InvariantCulture);
        foreach (var box in _dayBoxes) box.IsChecked = p.Schedule.Days.Contains((DayOfWeek)box.Tag);
        ScheduleStartBox.IsChecked = p.StartDownloads;
        ScheduleExpander.IsExpanded = p.Schedule.Kind != GrabberScheduleKind.Off;
        ScheduleKind_Changed(null, null);
    }

    /// <summary>Copies the controls into a project; false (after telling the user) when something is invalid.</summary>
    bool Collect(GrabberProject p)
    {
        if (BuildOptions() is not { } options) return false;
        var kind = (ScheduleKindBox.SelectedItem as Choice)?.Value as GrabberScheduleKind? ?? GrabberScheduleKind.Off;
        var schedule = new GrabberSchedule { Kind = kind };
        if (kind is GrabberScheduleKind.Daily or GrabberScheduleKind.Weekly)
        {
            if (!TimeOnly.TryParseExact(ScheduleTimeBox.Text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                ShowStep(1);
                ScheduleExpander.IsExpanded = true;
                Invalid(ScheduleTimeBox, "Write the time like 03:00 or 21:30.");
                return false;
            }
            schedule.Time = time;
            schedule.Days = _dayBoxes.Where(b => b.IsChecked == true).Select(b => (DayOfWeek)b.Tag).ToList();
        }
        if (kind == GrabberScheduleKind.EveryHours)
        {
            if (!int.TryParse(ScheduleHoursBox.Text.Trim(), out int hours) || hours is < 1 or > 720)
            {
                ShowStep(1);
                ScheduleExpander.IsExpanded = true;
                Invalid(ScheduleHoursBox, "Hours between runs: a number from 1 to 720.");
                return false;
            }
            schedule.Hours = hours;
        }
        p.SetOptions(options);
        p.Schedule = schedule;
        p.StartDownloads = ScheduleStartBox.IsChecked == true;
        p.Folder = FolderBox.Text.Trim() is { Length: > 0 } f ? f : null;
        p.Category = (CategoryBox.SelectedItem as Choice)?.Value as string;
        p.QueueId = (QueueBox.SelectedItem as QueueSettings)?.Id;
        return true;
    }

    // MARK: Buttons

    void ProjectNew_Click(object sender, RoutedEventArgs e)
    {
        if (_step == 3) return;
        _project = null;
        _loadingProject = true;
        ProjectBox.SelectedIndex = 0;
        _loadingProject = false;
        Apply(new GrabberProject { StartUrl = "" });
        ShowProjectInfo();
        ShowStep(1);
        UrlBox.Focus();
    }

    void ProjectSave_Click(object sender, RoutedEventArgs e)
    {
        if (_project is null) { ProjectSaveAs_Click(sender, e); return; }
        var choices = new GrabberProject();
        if (!Collect(choices)) return;
        GrabberProject? saved;
        try
        {
            // Read-change-write under the projects' lock: keeps what a scheduled run recorded meanwhile.
            saved = _projects.Update(_project.Id, q => CopyChoices(choices, q));
            if (saved is null)
            {
                // Deleted meanwhile (by another window): save it again as it is shown here.
                choices.Id = _project.Id;
                choices.Name = _project.Name;
                _projects.Save(choices);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Haul couldn't save the project.\n\n" + ex.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ReloadProjects(_project.Id);
    }

    /// <summary>Everything the window edits (not the name, run history or seen files).</summary>
    static void CopyChoices(GrabberProject from, GrabberProject to)
    {
        to.SetOptions(from.ToOptions());
        to.Schedule = from.Schedule;
        to.StartDownloads = from.StartDownloads;
        to.Folder = from.Folder;
        to.Category = from.Category;
        to.QueueId = from.QueueId;
    }

    void ProjectSaveAs_Click(object sender, RoutedEventArgs e)
    {
        string suggestion = LinkDetection.AsWebLink(UrlBox.Text) is { } u ? u.Host : "Grabber project";
        if (Ask("Save grabber project", "Name for this project:", _project is null ? suggestion : _project.Name + " (copy)") is not { } name) return;
        var p = new GrabberProject { Name = name };
        if (_project is not null && _projects.Get(_project.Id) is { } old) foreach (var seen in old.Seen) p.Seen.Add(seen);
        if (!Collect(p)) return;
        Save(p);
    }

    void Save(GrabberProject p)
    {
        try { _projects.Save(p); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Haul couldn't save the project.\n\n" + ex.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ReloadProjects(p.Id);
    }

    void ProjectRename_Click(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        if (Ask("Rename grabber project", "New name:", _project.Name) is not { } name) return;
        _projects.Rename(_project.Id, name);
        ReloadProjects(_project.Id);
    }

    void ProjectDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        if (MessageBox.Show(this, $"Delete the project \"{_project.Name}\"? Its schedule stops. Downloads it already added stay in the list.",
                "Haul", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        _projects.Delete(_project.Id);
        _project = null;
        ReloadProjects(null);
    }

    /// <summary>After files from a hand-started search were added: remember them in the open project.</summary>
    void RecordRunInProject(GrabberResult? result, int added)
    {
        if (_project is null || result is null) return;
        try
        {
            // The user has looked at every file of this search, so a scheduled run won't offer them again.
            _projects.Update(_project.Id, p =>
            {
                foreach (var f in result.Files) p.Seen.Add(f.Url.AbsoluteUri);
                p.Seen.TrimTo(GrabberProjects.MaxSeen);
                p.LastRun = DateTimeOffset.Now;
                p.LastResult = $"{Shell.Count(result.Files.Count, "file")} found; {added:N0} added by hand.";
            });
        }
        catch (Exception) { }
    }

    /// <summary>2000000 → "2M", 1500 → "1500" (exact, and read back by Format.ParseSize).</summary>
    static string SizeText(long bytes) =>
        bytes != 0 && bytes % 1_000_000_000 == 0 ? $"{bytes / 1_000_000_000}G" :
        bytes != 0 && bytes % 1_000_000 == 0 ? $"{bytes / 1_000_000}M" :
        bytes != 0 && bytes % 1000 == 0 ? $"{bytes / 1000}K" : bytes.ToString(CultureInfo.InvariantCulture);

    /// <summary>A one-line question box.</summary>
    string? Ask(string title, string prompt, string initial)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 0), MinWidth = 320 };
        var dialog = new Window
        {
            Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        Theme.Attach(dialog);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text(prompt));
        panel.Children.Add(box);
        panel.Children.Add(Shell.ButtonRow(
            Shell.Button("OK", () => { dialog.DialogResult = true; }, isDefault: true),
            Shell.Button("Cancel", () => { dialog.DialogResult = false; }, isCancel: true)));
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true && box.Text.Trim() is { Length: > 0 } name ? name : null;
    }
}
