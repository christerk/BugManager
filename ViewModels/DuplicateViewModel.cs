using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// One report marked as a duplicate of the report in the pane: a collapsed row that opens, in place,
/// to the duplicate's own report and thread, read-only. Duplicates often carry what the original
/// lacks — a replay, a second account of it — so it stays readable without leaving the original.
/// </summary>
/// <remarks>The thread is fetched the first time the row is opened, and kept.</remarks>
public sealed partial class DuplicateViewModel : ObservableObject
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<BugComment>>> _loadThread;
    private readonly Action<BugImageViewModel>? _onViewImage;
    private readonly TranslationService? _translator;
    private bool _loaded;

    public DuplicateViewModel(
        BugSummary bug,
        Func<string, CancellationToken, Task<IReadOnlyList<BugComment>>> loadThread,
        Action<string> open,
        Action<BugImageViewModel>? onViewImage = null,
        TranslationService? translator = null)
    {
        Bug = bug;
        _loadThread = loadThread;
        _onViewImage = onViewImage;
        _translator = translator;
        OpenCommand = new RelayCommand(() => open(bug.Id));
    }

    public BugSummary Bug { get; }

    public string Id => Bug.Id;

    public string Number => "#" + Bug.Id;

    public string Title => Format.Title(Bug.Title);

    public string Status => Bug.Status ?? string.Empty;

    /// <summary>"Needs info · filed 2026-08-14 · 3 comments".</summary>
    public string Meta => string.Join(" · ", new[]
    {
        Format.Status(Bug.Status),
        Format.Date(Bug.ReportDate) is { Length: > 0 } date ? "filed " + date : string.Empty,
        Format.Posts(Bug.NumPosts),
    }.Where(part => part.Length > 0));

    /// <summary>Opens the duplicate itself in the pane, with Back to return.</summary>
    public IRelayCommand OpenCommand { get; }

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadError))]
    private string _loadError = string.Empty;

    public bool HasLoadError => LoadError.Length > 0;

    /// <summary>The report's own text when the thread doesn't open with it; empty when it does.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBody))]
    private string _body = string.Empty;

    public bool HasBody => Body.Length > 0;

    /// <summary>The duplicate's thread, the report itself first.</summary>
    public ObservableCollection<BugCommentViewModel> Thread { get; } = new();

    /// <summary>The chevron: down when closed, up when open.</summary>
    public string ExpandGlyph => IsExpanded ? "" : "";

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandGlyph));
        if (value && !_loaded && !IsLoading)
        {
            _ = LoadAsync();
        }
    }

    /// <summary>Fetches the thread; the view models' checks await it.</summary>
    public async Task LoadAsync()
    {
        IsLoading = true;
        LoadError = string.Empty;
        try
        {
            var comments = await _loadThread(Bug.Id, CancellationToken.None);
            var opening = MainViewModel.OpeningComment(comments, Bug.Text);
            Body = opening is null ? Bug.Text?.Trim() ?? string.Empty : string.Empty;

            Thread.Clear();
            foreach (var comment in comments.Where(comment => !BugCommentViewModel.IsEmpty(comment)))
            {
                Thread.Add(new BugCommentViewModel(Bug.Id, comment, Thread.Count == 0, _onViewImage, _translator));
            }

            _loaded = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LoadError = "Couldn't load #" + Bug.Id + ": " + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public override string ToString() => Number + " " + Title;
}
