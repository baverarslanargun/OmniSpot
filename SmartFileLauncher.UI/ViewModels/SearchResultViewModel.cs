using System.ComponentModel;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaImageSource = System.Windows.Media.ImageSource;
using MediaSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace SmartFileLauncher.UI.ViewModels;

public class SearchResultViewModel : INotifyPropertyChanged
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public double Score { get; set; }
    public string Icon { get; set; } = "file";
    public bool IsDirectory { get; set; }
    private string? _highlightQuery;

    public string? HighlightQuery
    {
        get => _highlightQuery;
        set
        {
            if (_highlightQuery == value) return;
            _highlightQuery = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HighlightQuery)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NameHighlightQuery)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PathHighlightQuery)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardLocation)));
        }
    }

    public string? PathHighlightQuery => HighlightQuery?.Contains('\\') == true ? HighlightQuery : null;
    public string? NameHighlightQuery => PathHighlightQuery is null ? HighlightQuery : null;
    public string? CardLocation => PathHighlightQuery is null ? Location : FullPath;

    private static MediaBrush GetFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new MediaSolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly MediaBrush DefaultFolderColor = GetFrozenBrush(99, 102, 241);
    private static readonly MediaBrush DefaultFolderColorLight = GetFrozenBrush(129, 140, 248);

    public MediaBrush FolderColor { get; set; } = DefaultFolderColor;
    public MediaBrush FolderColorLight { get; set; } = DefaultFolderColorLight;

    private MediaImageSource? _thumbnail;

    public MediaImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (_thumbnail != value)
                SetThumbnail(value, Services.ThumbnailFraming.IsOpaque(value));
        }
    }

    public bool ThumbnailHasFrame { get; private set; }

    internal void SetThumbnail(MediaImageSource? thumbnail, bool hasFrame)
    {
        if (_thumbnail == thumbnail) return;
        _thumbnail = thumbnail;
        ThumbnailHasFrame = hasFrame;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailHasFrame)));
    }

    private bool _isNew;
    private bool _isTransferSelected;
    private bool _isCut;
    private string? _location;
    private bool _selectionArriving;

    public bool SelectionArriving
    {
        get => _selectionArriving;
        set
        {
            if (_selectionArriving == value) return;
            _selectionArriving = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionArriving)));
        }
    }

    public string? Location
    {
        get => _location;
        set
        {
            if (_location == value) return;
            _location = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Location)));
            if (PathHighlightQuery is null)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardLocation)));
        }
    }

    public bool IsTransferSelected
    {
        get => _isTransferSelected;
        set
        {
            if (_isTransferSelected == value) return;
            _isTransferSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTransferSelected)));
        }
    }

    public bool IsCut
    {
        get => _isCut;
        set
        {
            if (_isCut == value) return;
            _isCut = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCut)));
        }
    }

    public bool IsNew
    {
        get => _isNew;
        set
        {
            if (_isNew == value) return;
            _isNew = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsNew)));
        }
    }

    private bool _isRemoving;

    public bool IsRemoving
    {
        get => _isRemoving;
        set
        {
            if (_isRemoving == value) return;
            _isRemoving = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRemoving)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetFolderColors(string folderName)
    {
        var name = folderName.ToLowerInvariant();

        if (name.Contains("document") || name.Contains("belgeler") || name == "documents")
        {
            FolderColor = GetFrozenBrush(59, 130, 246);
            FolderColorLight = GetFrozenBrush(96, 165, 250);
        }
        else if (name.Contains("download") || name.Contains("indirilenler") || name == "downloads")
        {
            FolderColor = GetFrozenBrush(16, 185, 129);
            FolderColorLight = GetFrozenBrush(52, 211, 153);
        }
        else if (name.Contains("desktop") || name.Contains("masaüstü") || name == "masaüstü")
        {
            FolderColor = GetFrozenBrush(139, 92, 246);
            FolderColorLight = GetFrozenBrush(167, 139, 250);
        }
        else if (name.Contains("music") || name.Contains("müzik") || name == "music")
        {
            FolderColor = GetFrozenBrush(236, 72, 153);
            FolderColorLight = GetFrozenBrush(244, 114, 182);
        }
        else if (name.Contains("picture") || name.Contains("resim") || name == "pictures")
        {
            FolderColor = GetFrozenBrush(245, 158, 11);
            FolderColorLight = GetFrozenBrush(251, 191, 36);
        }
        else if (name.Contains("video") || name.Contains("videolar") || name == "videos")
        {
            FolderColor = GetFrozenBrush(239, 68, 68);
            FolderColorLight = GetFrozenBrush(248, 113, 113);
        }
        else
        {
            FolderColor = DefaultFolderColor;
            FolderColorLight = DefaultFolderColorLight;
        }
    }
}
