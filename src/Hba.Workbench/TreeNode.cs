using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media.Imaging;
using Hba.Core;

namespace Hba.Workbench;

// One node in the explorer tree. Folders are virtual (derived from '/'-split entry paths,
// per the format's path-addressing) and carry no Entry; leaves carry the archive Entry.
// An archive-root node (one per opened .hba) is a folder whose IsArchiveRoot is true.
public sealed class TreeNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    private string _name = "";

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
    }

    public string FullPath { get; init; } = "";
    public Bitmap? Icon { get; init; }
    public Entry? Entry { get; init; }
    public bool IsArchiveRoot { get; init; }
    public bool IsManifest { get; init; } // synthesized read-only manifest listing node
    public OpenArchive? Owner { get; init; }
    public int FrameIndex { get; init; } = -1; // >= 0 for a frame child node of a spritesheet
    public ObservableCollection<TreeNode> Children { get; } = new();

    public bool IsFolder => Entry is null;
    public bool IsFrame => FrameIndex >= 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
