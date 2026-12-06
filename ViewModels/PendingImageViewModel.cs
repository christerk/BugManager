using System.Globalization;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>A picture pasted into the comment box, waiting to go out with the comment.</summary>
/// <remarks>
/// Once uploaded it remembers its id, so a comment that fails after the upload doesn't send the
/// picture a second time when it's retried.
/// </remarks>
public sealed class PendingImageViewModel
{
    public PendingImageViewModel(byte[] data, string fileName, string contentType, Action<PendingImageViewModel> remove)
    {
        Data = data;
        FileName = fileName;
        ContentType = contentType;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    /// <summary>The encoded picture, as it will be uploaded; the thumbnail is drawn from it too.</summary>
    public byte[] Data { get; }

    public string FileName { get; }

    public string ContentType { get; }

    /// <summary>FUMBBL's id for it once uploaded; null until then.</summary>
    public long? UploadedId { get; set; }

    /// <summary>"pasted-1.png · 240 KB".</summary>
    public string Label => FileName + "  ·  " + Size(Data.Length);

    public IRelayCommand RemoveCommand { get; }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        < 1024 * 1024 => (bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / (1024d * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
    };

    public override string ToString() => Label;
}
