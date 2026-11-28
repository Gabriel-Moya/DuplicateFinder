using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DuplicateFinder.Core;

namespace DuplicateFinder.GUI;

/// <summary>Shared byte formatting used throughout the UI.</summary>
internal static class ByteFormat
{
    public static string Humanize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {units[unit]}";
    }
}

/// <summary>
/// One file row inside a duplicate group. Owns its checkbox state and is the
/// enforcement point for the "Golden Rule": it refuses to become selected if doing
/// so would leave its group with zero unselected files.
/// </summary>
public sealed class DuplicateFileViewModel : INotifyPropertyChanged
{
    private bool _isSelected;

    public DuplicateFileViewModel(DuplicateFile model) => Model = model;

    public DuplicateFile Model { get; }

    /// <summary>Back-reference set by the parent group when the row is added.</summary>
    public DuplicateGroupViewModel? Group { get; internal set; }

    public string FileName => Model.FileName;
    public string FullPath => Model.FullPath;
    public string? DirectoryName => Model.DirectoryName;
    public DateTime LastModified => Model.LastWriteTimeUtc.ToLocalTime();
    public string SizeDisplay => ByteFormat.Humanize(Model.SizeBytes);

    /// <summary>True for the file the UI marks as the suggested "keep" (oldest).</summary>
    public bool IsSuggestedOriginal { get; internal set; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;

            // GOLDEN RULE: you may never check the last remaining unselected file in
            // a group. At least one copy must survive as the "original".
            if (value && Group is not null && Group.SelectedCount >= Group.FileCount - 1)
            {
                Group.RaiseBlockedSelection();
                // Re-notify so a bound CheckBox snaps back to unchecked.
                OnPropertyChanged();
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
            Group?.OnChildSelectionChanged();
        }
    }

    /// <summary>
    /// Sets the backing field without triggering the Golden Rule guard. Used by
    /// batch operations that already guarantee one survivor stays unselected.
    /// </summary>
    internal void SetSelectedInternal(bool value)
    {
        if (_isSelected == value) return;
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// A group of confirmed-identical files. Exposes a header summary and tracks how
/// many of its children are currently selected for deletion.
/// </summary>
public sealed class DuplicateGroupViewModel : INotifyPropertyChanged
{
    public DuplicateGroupViewModel(DuplicateGroup group)
    {
        Hash = group.Hash;
        SizeBytes = group.SizeBytes;
        ReclaimableBytes = group.ReclaimableBytes;

        // The oldest file (earliest last-write) is suggested as the original to keep.
        var oldest = group.Files
            .OrderBy(f => f.LastWriteTimeUtc)
            .First();

        var rows = new List<DuplicateFileViewModel>();
        foreach (var file in group.Files.OrderBy(f => f.LastWriteTimeUtc))
        {
            var vm = new DuplicateFileViewModel(file)
            {
                Group = this,
                IsSuggestedOriginal = ReferenceEquals(file, oldest)
            };
            rows.Add(vm);
        }
        Files = new ObservableCollection<DuplicateFileViewModel>(rows);
    }

    public string Hash { get; }
    public long SizeBytes { get; }
    public long ReclaimableBytes { get; }
    public ObservableCollection<DuplicateFileViewModel> Files { get; }

    public int FileCount => Files.Count;
    public int SelectedCount => Files.Count(f => f.IsSelected);

    public string Header =>
        $"{FileCount} cópias  ·  {ByteFormat.Humanize(SizeBytes)} cada  ·  " +
        $"recuperável {ByteFormat.Humanize(ReclaimableBytes)}";

    public string SelectionSummary =>
        $"{SelectedCount} de {FileCount} marcado(s) para exclusão";

    /// <summary>Raised when a selection was blocked by the Golden Rule.</summary>
    public event EventHandler? BlockedSelection;
    internal void RaiseBlockedSelection() => BlockedSelection?.Invoke(this, EventArgs.Empty);

    internal void OnChildSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
