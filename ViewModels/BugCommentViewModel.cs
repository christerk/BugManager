using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// An image attached to a comment: shown as a thumbnail in the thread, and enlarged in the window's
/// image viewer when clicked.
/// </summary>
public sealed class BugImageViewModel
{
    /// <param name="onView">
    /// What clicking the thumbnail does — the main view model opens the viewer. A callback on the item,
    /// like the cards', because a template can't reach the window's view model in WinUI 3.
    /// </param>
    public BugImageViewModel(int imageId, Action<BugImageViewModel>? onView = null)
    {
        ImageId = imageId;
        Label = "image " + imageId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ImageUri = new Uri(FumbblBugClient.ImageUrl(imageId));
        ViewCommand = new RelayCommand(() => onView?.Invoke(this));
    }

    public int ImageId { get; }

    public string Label { get; }

    /// <summary>The picture itself, at fumbbl.com/i/{id}. Thumbnail and viewer both load this.</summary>
    public Uri ImageUri { get; }

    /// <summary>Opens the image in the window's viewer.</summary>
    public IRelayCommand ViewCommand { get; }
}

/// <summary>
/// One entry in the comment thread. Changing a report's tags posts an entry with a system
/// <see cref="BugComment.Note"/> ("Added tags: App / FFB"); the person may also write a comment
/// with it, or not.
/// </summary>
/// <remarks>
/// An entry that is nothing but the tag change — no text, no pictures — is <see cref="IsNote"/>
/// and renders as one small, grayed line so it doesn't compete with the discussion. An entry
/// with something written keeps its normal look and shows the tag change underneath it
/// (<see cref="HasSideNote"/>), rather than losing it.
/// </remarks>
public sealed class BugCommentViewModel
{
    public BugCommentViewModel(string bugId, BugComment comment, bool isFirst, Action<BugImageViewModel>? onViewImage = null, TranslationService? translator = null)
    {
        BugId = bugId;
        Comment = comment;
        IsFirst = isFirst;
        Text = HasBody && translator is not null ? new TranslatableText(Body, translator) : null;

        var images = comment.Images ?? Array.Empty<int>();
        Images = images.Select(id => new BugImageViewModel(id, onViewImage)).ToArray();
    }

    public string BugId { get; }

    public BugComment Comment { get; }

    /// <summary>True for the first entry, which doubles as the report body.</summary>
    public bool IsFirst { get; }

    /// <summary>Raw BBCode for the attached <c>BbCodeText</c> properties.</summary>
    public string Body => Comment.Comment ?? string.Empty;

    public string Author => string.IsNullOrWhiteSpace(Comment.Author) ? "unknown" : Comment.Author!;

    public string DateLabel => Format.DateTime(Comment.Date);

    /// <summary>Header line, e.g. "BaronBucky · 2026-09-16 06:19".</summary>
    public string AuthorLine => Author + (DateLabel.Length > 0 ? "  ·  " + DateLabel : string.Empty);

    /// <summary>System note text (tag changes, status changes), or empty.</summary>
    public string Note => Comment.Note?.Trim() ?? string.Empty;

    /// <summary>True when the entry is only a tag change: a note, nothing written, nothing attached.</summary>
    public bool IsNote => Note.Length > 0 && string.IsNullOrWhiteSpace(Comment.Comment) && (Comment.Images?.Count ?? 0) == 0;

    /// <summary>A tag change made alongside a written comment or pictures, shown small beneath them.</summary>
    public bool HasSideNote => Note.Length > 0 && !IsNote;

    /// <summary>
    /// Who did what, for <see cref="IsNote"/> entries: "Rijssiej added tags: App / FFB". The date goes
    /// on the right of the line, as on a comment.
    /// </summary>
    public string NoteAction => Note.Length == 0 ? Author : Author + " " + char.ToLowerInvariant(Note[0]) + Note[1..];

    public bool HasBody => !IsNote && Body.Trim().Length > 0;

    /// <summary>The written text with its Translate link; null when nothing is written.</summary>
    public TranslatableText? Text { get; }

    /// <summary>
    /// Nothing in it at all: no text, no pictures, no tag change. The tracker keeps such entries;
    /// the thread leaves them out.
    /// </summary>
    public static bool IsEmpty(BugComment comment) =>
        string.IsNullOrWhiteSpace(comment.Comment) && (comment.Images?.Count ?? 0) == 0 && string.IsNullOrWhiteSpace(comment.Note);

    public IReadOnlyList<BugImageViewModel> Images { get; }

    public bool HasImages => Images.Count > 0;
}
