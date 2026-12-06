using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// Writing a comment on the open report, under its thread, with pictures pasted in.
/// </summary>
/// <remarks>
/// <para>
/// Each report keeps its own draft — text and pictures — for as long as the app runs, so following a
/// link or opening another card doesn't lose a half-written comment; posting, or emptying it, forgets
/// it. A post goes out as the signed-in account and takes the same one-change-at-a-time turn as a tag
/// or status change.
/// </para>
/// <para>
/// Posting is two steps, as on the site: each picture is uploaded (<c>image/upload</c>) for an id,
/// then the comment goes out naming those ids. Only once FUMBBL accepts the comment is the draft
/// emptied and the thread reloaded to show it; a refusal keeps everything and says why under the box,
/// and pictures already uploaded keep their ids so a retry doesn't send them again.
/// </para>
/// </remarks>
public sealed partial class MainViewModel
{
    /// <summary>A report's unposted comment.</summary>
    private sealed record Draft(string Text, IReadOnlyList<PendingImageViewModel> Images);

    /// <summary>Unposted drafts of reports not in the pane, by report id.</summary>
    private readonly Dictionary<string, Draft> _drafts = new(StringComparer.Ordinal);

    /// <summary>The report <see cref="NewComment"/> and <see cref="PendingImages"/> belong to.</summary>
    private string? _draftFor;

    /// <summary>Numbers pasted pictures: pasted-1.png, pasted-2.png…</summary>
    private int _pastedCount;

    /// <summary>The comment being written, as BBCode.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PostCommentCommand))]
    private string _newComment = string.Empty;

    /// <summary>Pictures pasted into the open report's comment, in the order they'll be attached.</summary>
    public ObservableCollection<PendingImageViewModel> PendingImages { get; } = new();

    public bool HasPendingImages => PendingImages.Count > 0;

    /// <summary>Why the last post failed, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommentError))]
    private string _commentError = string.Empty;

    /// <summary>True while this pane's comment is on its way.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PostCommentLabel), nameof(CanTypeComment))]
    private bool _isPostingComment;

    /// <summary>"Uploading picture 1 of 2…" while posting, so a slow upload says what it's doing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PostCommentLabel))]
    private string _postingStep = string.Empty;

    /// <summary>True while the box shows the rendered comment instead of its text.</summary>
    [ObservableProperty]
    private bool _isPreviewingComment;

    public bool HasCommentError => CommentError.Length > 0;

    public string PostCommentLabel => IsPostingComment ? (PostingStep.Length > 0 ? PostingStep : "Posting…") : "Post comment";

    /// <summary>The box takes typing unless its comment is being posted.</summary>
    public bool CanTypeComment => !IsPostingComment;

    /// <summary>Whether a report has a draft waiting, open or not.</summary>
    public bool HasDraft(string bugId) =>
        _draftFor == bugId ? NewComment.Trim().Length > 0 || PendingImages.Count > 0 : _drafts.ContainsKey(bugId);

    partial void OnIsSavingChanged(bool value) => PostCommentCommand.NotifyCanExecuteChanged();

    private void OnPendingImagesChanged()
    {
        OnPropertyChanged(nameof(HasPendingImages));
        PostCommentCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// A picture pasted into the comment box (already encoded, PNG for a copied bitmap). Ignored with
    /// no report open or while a comment is going out.
    /// </summary>
    public PendingImageViewModel? AddPendingImage(byte[] data, string contentType, string? fileName = null)
    {
        if (_detailItem is null || IsPostingComment || data.Length == 0)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(fileName)
            ? "pasted-" + ++_pastedCount + (contentType.EndsWith("jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png")
            : fileName.Trim();
        var image = new PendingImageViewModel(data, name, contentType, RemovePendingImage);
        PendingImages.Add(image);
        CommentError = string.Empty;
        OnPendingImagesChanged();
        return image;
    }

    private void RemovePendingImage(PendingImageViewModel image)
    {
        if (!IsPostingComment && PendingImages.Remove(image))
        {
            OnPendingImagesChanged();
        }
    }

    /// <summary>The pane moved to <paramref name="bugId"/> (or closed): put the draft away and take out that report's.</summary>
    private void SwitchDraft(string? bugId)
    {
        if (_draftFor == bugId)
        {
            return;
        }

        if (_draftFor is { } previous)
        {
            if (NewComment.Trim().Length > 0 || PendingImages.Count > 0)
            {
                _drafts[previous] = new Draft(NewComment, PendingImages.ToList());
            }
            else
            {
                _drafts.Remove(previous);
            }
        }

        _draftFor = bugId;
        var draft = bugId is not null && _drafts.Remove(bugId, out var kept) ? kept : null;
        NewComment = draft?.Text ?? string.Empty;
        PendingImages.Clear();
        foreach (var image in draft?.Images ?? Array.Empty<PendingImageViewModel>())
        {
            PendingImages.Add(image);
        }

        OnPendingImagesChanged();
        CommentError = string.Empty;
        IsPreviewingComment = false;
    }

    private bool CanPostComment() =>
        CanEdit && !IsSaving && _detailItem is not null && (NewComment.Trim().Length > 0 || PendingImages.Count > 0);

    [RelayCommand(CanExecute = nameof(CanPostComment))]
    private async Task PostCommentAsync()
    {
        var item = _detailItem;
        var text = NewComment.Trim();
        var images = PendingImages.ToList();
        if (item is null || (text.Length == 0 && images.Count == 0))
        {
            return;
        }

        if (!CanEdit)
        {
            CommentError = "Sign in under Settings › Account to comment.";
            return;
        }

        if (IsSaving)
        {
            return;
        }

        IsSaving = true;
        IsPostingComment = true;
        CommentError = string.Empty;
        try
        {
            for (var i = 0; i < images.Count; i++)
            {
                if (images[i].UploadedId is null)
                {
                    PostingStep = images.Count == 1 ? "Uploading picture…" : $"Uploading picture {i + 1} of {images.Count}…";
                    images[i].UploadedId = await _client.UploadImageAsync(images[i].Data, images[i].FileName, images[i].ContentType);
                }
            }

            PostingStep = "Posting…";
            await _client.PostCommentAsync(item.Id, text, images.Select(image => image.UploadedId!.Value).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ReferenceEquals(_detailItem, item))
            {
                CommentError = "Couldn't post the comment: " + ex.Message;
            }
            else
            {
                ErrorMessage = $"Couldn't post the comment on #{item.Id}: {ex.Message} The draft is kept there.";
            }

            return;
        }
        finally
        {
            IsSaving = false;
            IsPostingComment = false;
            PostingStep = string.Empty;
        }

        // Posted: the draft goes, wherever it is now kept.
        if (_draftFor == item.Id)
        {
            NewComment = string.Empty;
            PendingImages.Clear();
            OnPendingImagesChanged();
            IsPreviewingComment = false;
        }
        else
        {
            _drafts.Remove(item.Id);
        }

        item.Bug = item.Bug with { NumPosts = item.Bug.NumPosts + 1 };

        if (ReferenceEquals(_detailItem, item))
        {
            await LoadDetailAsync(item);
        }
    }
}
