using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// Drives the whole window: the tag filter, the group-by category, the board of report cards, and
/// the detail pane that slides in over the board's right-hand side.
/// </summary>
/// <remarks>
/// <para>
/// Collection changes happen on whichever thread the awaited API calls resume on. The view model
/// is created on the UI thread and the awaits here never use <c>ConfigureAwait(false)</c>, so the
/// captured sync context puts every <see cref="ObservableCollection{T}"/> change back on the UI
/// thread. Keep that true if this class is reused elsewhere.
/// </para>
/// <para>
/// Selecting a bug fires two POSTs (<c>details</c> and <c>comments</c>) at once. A fast click
/// through several cards would otherwise let a slow reply overwrite a newer selection, so each load
/// gets its own <see cref="CancellationTokenSource"/> and stale results are dropped.
/// </para>
/// <para>
/// Nothing selects a report by itself: a search fills the board and leaves the pane shut, because
/// opening it costs two requests for a report nobody asked to read.
/// </para>
/// </remarks>
public sealed partial class MainViewModel : ObservableObject
{
    /// <summary>How the tracker spells a tag's category: <c>Skill / Blitz</c> is Blitz within Skill.</summary>
    private const string CategorySeparator = " / ";

    /// <summary>
    /// The axis the board opens on with nothing remembered: the tracker's own pipeline. Not <c>App</c>,
    /// which is no longer an axis at all — see <see cref="AppCategory"/>.
    /// </summary>
    private const string DefaultGroupCategory = StatusAxis;

    /// <summary>
    /// The category the quick-filter buttons already cover. Grouping by it as well would only lay the
    /// same three choices out as columns, so it is kept out of the picker.
    /// </summary>
    private const string AppCategory = "App";

    private static bool IsAppCategory(string category) =>
        string.Equals(category, AppCategory, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The picker's entry for the other kind of axis: one column per status instead of one per tag.
    /// Named like a category so the box holds one list, because the question it answers is the same —
    /// what the columns divide the reports by — whichever answer is chosen.
    /// </summary>
    public const string StatusAxis = "Status";

    /// <summary>
    /// Statuses in the order a report walks through them, which is the order the columns go in: a
    /// status board then reads left to right as the tracker's own pipeline. A status the API has
    /// started sending that isn't in here still gets a column, after these.
    /// </summary>
    private static readonly string[] StatusOrder =
    {
        "new", "unconfirmed", "open", "needinfo", "accepted", "assessed",
        "retest", "fixing", "inprogress", "fixed", "resolved", "verified",
        "closed", "invalid", "wontfix",
    };

    private readonly FumbblBugClient _client;

    /// <summary>
    /// Cancels whichever detail load is in flight; only one is interesting at a time. Never
    /// disposed: the token is handed to <see cref="HttpClient"/>, and calling Cancel on a disposed
    /// source throws — which lands in a fire-and-forget task and silently stops the next selection
    /// from doing anything at all.
    /// </summary>
    private CancellationTokenSource? _detailLoad;

    /// <summary>
    /// Every row the last search returned, before the top-bar filter is applied. The list in the
    /// window is rebuilt from this, which is what makes switching tags instant and keeps the button
    /// counts steady while one of them is pressed.
    /// </summary>
    private readonly List<BugListItemViewModel> _allBugs = new();

    /// <summary>The pressed quick-filter button, or null when everything is shown.</summary>
    private AppTagButtonViewModel? _activeTagButton;

    /// <summary>Stops the view model's own button updates from reading back as someone clicking.</summary>
    private bool _syncingButtons;

    /// <summary>
    /// Every tag name the tracker's vocabulary offered, in the order it offered them. Both halves of
    /// the toolbar come out of this list: the <c>App / *</c> quick filters, and the categories the
    /// board can be grouped by.
    /// </summary>
    private readonly List<string> _tagNames = new();

    /// <summary>
    /// Tag ids by full label, compared without case. The write endpoint takes ids, and search's tags
    /// carry none, so these come from the vocabulary and from each report's details.
    /// </summary>
    private readonly Dictionary<string, string> _tagIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The column order chosen for each grouping, by grouping name without case: column keys left to
    /// right (see <see cref="ColumnKey"/>). Only groupings someone has reordered are here.
    /// </summary>
    private readonly Dictionary<string, List<string>> _columnOrders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The report the pane is showing, for rebuilding its classification rows.</summary>
    private BugListItemViewModel? _detailItem;

    /// <summary>
    /// Columns the user focused on, oldest first. Every one must hold for a report to show, on top of
    /// the app or text filter, and none of them depends on the board's axis — that is what lets the
    /// focus outlive a change of grouping.
    /// </summary>
    private readonly List<FocusFilter> _focusFilters = new();

    /// <summary>The card currently wearing the accent ring, so the previous one can be released.</summary>
    private BugListItemViewModel? _markedCard;

    /// <summary>
    /// The search box: free text matched loosely against each report's id, title and opening text
    /// (see <see cref="FuzzySearch"/>). Independent of the app buttons; both apply at once.
    /// </summary>
    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>The search box's words, as last applied, and each shown report's score against them.</summary>
    private IReadOnlyList<string> _searchTerms = Array.Empty<string>();

    private readonly Dictionary<BugListItemViewModel, double> _searchScores = new();

    /// <summary>How many reports' comments are read at once when finding out who posted where.</summary>
    private const int PosterReadsAtOnce = 4;

    /// <summary>
    /// Who has posted in each report, by report id, with the report's post count and last post id at
    /// the time — so a refresh only re-reads the threads that have had a post since.
    /// </summary>
    private readonly Dictionary<string, Posters> _posters = new(StringComparer.Ordinal);

    /// <summary>Cancels the background read of the threads when a newer list replaces the one it was for.</summary>
    private CancellationTokenSource? _posterReading;

    /// <param name="Links">Reports the thread links to (see <see cref="OutgoingLinks"/>).</param>
    private sealed record Posters(int NumPosts, int LastPost, IReadOnlyList<string> Names, IReadOnlySet<string> Links)
    {
        public bool IsCurrentFor(BugSummary bug) => NumPosts == bug.NumPosts && LastPost == bug.LastPost;
    }

    /// <summary>
    /// The background read of who posted where, started by every search. The window doesn't wait for
    /// it; the checks do.
    /// </summary>
    public Task PosterReading { get; private set; } = Task.CompletedTask;

    /// <summary>True while threads are still being read, so a search by name may not have found everyone yet.</summary>
    public bool IsReadingPosters { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private BugListItemViewModel? _selectedBug;

    /// <summary>Category on the X axis: the board gets one column per tag that starts with it.</summary>
    [ObservableProperty]
    private string? _groupCategory;

    /// <summary>The axis the board settles on when it is on offer: the last run's choice, else <c>App</c>.</summary>
    private readonly string _preferredCategory = DefaultGroupCategory;

    /// <summary>True once the picker holds a category someone chose, so the starting preference stands down.</summary>
    private bool _categoryChosen;

    /// <summary>Categories the settings panel has taken out of the picker, compared without case.</summary>
    private readonly HashSet<string> _hiddenCategories = new(UserSettings.DefaultHiddenCategories, StringComparer.OrdinalIgnoreCase);

    /// <summary>True only while <see cref="RefreshGroupCategories"/> is assigning the starting category.</summary>
    private bool _settingDefaultCategory;

    /// <summary>
    /// Whether the detail pane is slid in. Only a click on a card opens it, and only closing it or
    /// clicking another card changes it — nothing in the search path touches this.
    /// </summary>
    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoResults))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoComments))]
    private bool _isDetailBusy;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    // Detail pane. Populated from the list row immediately, then refined by the two detail calls.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoComments))]
    private bool _hasDetail;

    [ObservableProperty]
    private string _detailId = string.Empty;

    /// <summary>Raw bug id of the selection, for building links.</summary>
    [ObservableProperty]
    private string _detailBugId = string.Empty;

    [ObservableProperty]
    private string _detailTitle = string.Empty;

    [ObservableProperty]
    private string _detailStatus = string.Empty;

    [ObservableProperty]
    private string _detailStatusLabel = string.Empty;

    [ObservableProperty]
    private string _detailTagsText = string.Empty;

    /// <summary>"filed 2026-09-14", from the list row.</summary>
    private string _detailFiled = string.Empty;

    /// <summary>"4 comments", once the thread is in; empty until then.</summary>
    private string _detailPosts = string.Empty;

    /// <summary>The line beside the number: who reported it, how many replies, when it was filed.</summary>
    public string DetailMeta => string.Join("  ·  ", new[] { DetailReporter, _detailPosts, _detailFiled }.Where(part => part.Length > 0));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailMeta))]
    private string _detailReporter = string.Empty;

    private void SetDetailCounts(string filed, string posts)
    {
        _detailFiled = filed;
        _detailPosts = posts;
        OnPropertyChanged(nameof(DetailMeta));
    }

    [ObservableProperty]
    private string _detailBody = string.Empty;

    /// <summary>The report body with its Translate link; replaced whenever the body changes.</summary>
    [ObservableProperty]
    private TranslatableText _detailText;

    partial void OnDetailBodyChanged(string value) => DetailText = new TranslatableText(value, Translator);

    /// <summary>Turns report and comment text into English; shared by every Translate link.</summary>
    public TranslationService Translator { get; }

    /// <summary>The settings panel's Translation section.</summary>
    public TranslationSettingsViewModel Translation { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailUri))]
    private string _detailWebUrl = string.Empty;

    /// <summary>The attachment shown enlarged over the window, or null when the viewer is shut.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImageViewerOpen))]
    private BugImageViewModel? _viewedImage;

    /// <summary>True once a search has completed, so an empty list can say "no results" rather than nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoResults))]
    private bool _hasSearched;

    /// <summary>Result rows.</summary>
    public ObservableCollection<BugListItemViewModel> Bugs { get; } = new();

    /// <summary>Comment thread for the selected bug, oldest first — without the opening comment when that is the report itself.</summary>
    public ObservableCollection<BugCommentViewModel> Comments { get; } = new();

    /// <summary>Attachments of the report itself, shown under the written report rather than in the thread.</summary>
    public ObservableCollection<BugImageViewModel> DetailImages { get; } = new();

    public bool HasDetailImages => DetailImages.Count > 0;

    /// <summary>
    /// Quick-filter buttons for the top bar: the <c>App / *</c> tags from the tracker's vocabulary,
    /// followed by the button for reports with no app tag.
    /// </summary>
    public ObservableCollection<AppTagButtonViewModel> AppTagButtons { get; } = new();

    /// <summary>
    /// The header's filter section: one removable pill per focus filter, plus one for a text filter
    /// typed into the box. The app filter is not repeated here; its own buttons show it.
    /// </summary>
    public ObservableCollection<FilterPillViewModel> ActiveFilters { get; } = new();

    public bool HasActiveFilters => ActiveFilters.Count > 0;

    /// <summary>"Clear all" is only worth offering once there is more than one pill to clear.</summary>
    public bool HasSeveralFilters => ActiveFilters.Count > 1;

    /// <summary>Tag categories the board can group by, taken from the tag names' prefixes.</summary>
    public ObservableCollection<string> GroupCategories { get; } = new();

    /// <summary>
    /// Every tag category the board could group by (not App, not Status), alphabetical, each with
    /// whether it is offered: the settings panel's list of tick boxes.
    /// </summary>
    public ObservableCollection<CategoryToggleViewModel> CategoryToggles { get; } = new();

    /// <summary>False until the first categories are known, so the settings panel can say why its list is empty.</summary>
    public bool HasCategoryToggles => CategoryToggles.Count > 0;

    /// <summary>The categories currently left out of the picker, in alphabetical order.</summary>
    public IReadOnlyList<string> HiddenCategories => _hiddenCategories.Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The board's columns, left to right, ungrouped last.</summary>
    public ObservableCollection<BugGroupViewModel> BoardGroups { get; } = new();

    /// <param name="client">API client; the default one talks to fumbbl.com.</param>
    /// <param name="restore">
    /// What the last run left chosen. The group-by category becomes the preferred axis (it wins as soon
    /// as it turns up, exactly like the built-in preference for <c>App</c> does). A quick filter is
    /// applied straight away, before its button exists, so the first board is already narrowed; the
    /// button is pressed when the vocabulary delivers it, and if it never does the filter carries on as
    /// the same text in the box.
    /// </param>
    /// <param name="credentials">
    /// Where the OAuth client is kept. The app passes Windows Credential Manager; left out, an empty
    /// in-memory store is used, so nothing signs in and no real credentials are ever read.
    /// </param>
    /// <param name="translationKey">
    /// Where the translation server's API key is kept; the app passes Windows Credential Manager. Left
    /// out, an empty in-memory store.
    /// </param>
    /// <param name="translator">The translation service; left out, one that talks to the real server configured.</param>
    public MainViewModel(FumbblBugClient? client = null, UserSettings? restore = null, ICredentialStore? credentials = null,
        ICredentialStore? translationKey = null, TranslationService? translator = null)
    {
        _client = client ?? new FumbblBugClient();
        Translator = translator ?? new TranslationService();
        Translation = new TranslationSettingsViewModel(Translator, translationKey ?? new InMemoryCredentialStore(), restore?.TranslationBaseUrl, restore?.TranslationModel);
        InitializeVirtualTags(restore);
        _showDuplicates = restore?.ShowDuplicates ?? false;
        _detailText = new TranslatableText(string.Empty, Translator);
        Account = new AccountViewModel(credentials ?? new InMemoryCredentialStore(), _client, restore?.TokenEndpoint);
        Account.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AccountViewModel.IsSignedIn))
            {
                OnPropertyChanged(nameof(CanEdit));
                OnPropertyChanged(nameof(CanMarkDuplicate));
                PostCommentCommand.NotifyCanExecuteChanged();
                RebuildDetailFields();
            }
        };

        foreach (var (axis, keys) in restore?.ColumnOrder ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            if (!string.IsNullOrWhiteSpace(axis) && keys is { Count: > 0 })
            {
                _columnOrders[axis.Trim()] = keys.Where(key => key is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        if (restore?.HiddenCategories is { } hidden)
        {
            _hiddenCategories.Clear();
            _hiddenCategories.UnionWith(hidden.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()));
        }

        // A remembered App axis predates App leaving the picker; it falls back to the default. A
        // remembered axis that has since been hidden simply never turns up, so Status stands in.
        if (!string.IsNullOrWhiteSpace(restore?.GroupBy) && !IsAppCategory(restore.GroupBy.Trim()))
        {
            _preferredCategory = restore.GroupBy.Trim();
        }

        foreach (var focus in (restore?.Focus ?? Array.Empty<string>()).Select(FocusFilter.Parse).OfType<FocusFilter>())
        {
            if (!_focusFilters.Any(existing => existing.SameAs(focus)))
            {
                _focusFilters.Add(focus);
            }
        }

        var filter = restore?.AppFilter?.Trim();
        if (string.Equals(filter, UserSettings.UncategorizedFilter, StringComparison.Ordinal))
        {
            _activeTagButton = new AppTagButtonViewModel(null, OnAppTagButtonToggled);
        }
        else if (!string.IsNullOrEmpty(filter))
        {
            // A stand-in until the vocabulary brings the real buttons, which then press its twin.
            _activeTagButton = new AppTagButtonViewModel(filter, OnAppTagButtonToggled);
        }

        // The "nothing here" messages depend on collection contents, which don't raise property
        // changed events on their own.
        Bugs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoResults));
        Comments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoComments));
        CategoryToggles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCategoryToggles));
        DetailImages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasDetailImages));
        AppTagButtons.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasAppTagButtons));
        ActiveFilters.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasActiveFilters));
            OnPropertyChanged(nameof(HasSeveralFilters));
        };
    }

    public bool HasError => ErrorMessage.Length > 0;

    /// <summary>Whether the enlarged image is showing over the window.</summary>
    public bool IsImageViewerOpen => ViewedImage is not null;

    /// <summary>Hide the button row entirely until the tag vocabulary has arrived.</summary>
    public bool HasAppTagButtons => AppTagButtons.Count > 0;

    public bool HasSelection => SelectedBug is not null;

    /// <summary>Show "no reports matched" only after a search that came back empty.</summary>
    public bool HasNoResults => HasSearched && !IsSearching && Bugs.Count == 0;

    /// <summary>Show "no comments yet" once the thread has loaded and really is empty.</summary>
    /// <summary>True when nobody has written anything yet; tag-change lines alone don't count.</summary>
    public bool HasNoComments => HasDetail && !IsDetailBusy && Comments.All(comment => comment.IsNote);

    /// <summary><see cref="DetailWebUrl"/> as a <see cref="Uri"/>, which is what HyperlinkButton binds to.</summary>
    public Uri? DetailUri =>
        Uri.TryCreate(DetailWebUrl, UriKind.Absolute, out var uri) ? uri : null;

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnSelectedBugChanged(BugListItemViewModel? value)
    {
        // One ring at a time. A report can be on two cards when it carries two tags from the grouped
        // category, and both of them should show the report that is open.
        if (ReferenceEquals(_markedCard, value))
        {
            return;
        }

        if (_markedCard is not null)
        {
            _markedCard.IsSelected = false;
        }

        _markedCard = value;

        if (value is not null)
        {
            value.IsSelected = true;
        }

        _ = LoadDetailAsync(value);
    }

    /// <summary>
    /// Remembers a choice that came from the picker rather than from the app settling on a starting
    /// category, so the starting preference is not applied over the user's head.
    /// </summary>
    partial void OnGroupCategoryChanged(string? value)
    {
        if (!_settingDefaultCategory)
        {
            _categoryChosen = true;
        }

        RebuildBoard();
    }

    /// <summary>
    /// <c>POST search</c> for the whole open list, replacing the board. Nothing is selected on its
    /// own, so no report's details are fetched until a card is clicked; a report that is open stays
    /// open when it survives the new filter, and keeps its pane (on whatever card is nearest) when it
    /// does not.
    /// </summary>
    [RelayCommand]
    public async Task SearchAsync()
    {
        var previouslySelectedId = SelectedBug?.Id;

        IsSearching = true;
        ErrorMessage = string.Empty;
        StatusText = "Loading…";

        try
        {
            var results = await _client.SearchAsync(null);

            // The server's search has a tag field that it accepts and ignores: every search comes
            // back as the whole open list. So the rows land here unfiltered, and the active button,
            // the search box and the focus filters narrow them afterwards.
            _allBugs.Clear();
            foreach (var bug in results)
            {
                _allBugs.Add(new BugListItemViewModel(WithVirtualTags(bug), OpenCard));
            }

            HasSearched = true;
            ApplyTagFilter(previouslySelectedId);
            RebuildTextLinks();
            PosterReading = ReadPostersAsync();
        }
        catch (FumbblApiException ex)
        {
            StatusText = "Search failed";
            ErrorMessage = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The window awaits this from an async void handler, where anything that escapes takes
            // the process down; an unexpected failure belongs in the error line like the rest.
            StatusText = "Search failed";
            ErrorMessage = "Search failed: " + ex.Message;
        }
        finally
        {
            IsSearching = false;
        }
    }

    /// <summary>
    /// Reads, a few at a time, the threads of every report on the list that hasn't been read since its
    /// last post, to learn who posted where; search returns no names. A search by name then finds
    /// every report the person posted in. Failures are skipped: that report just can't be found by
    /// its posters until the next refresh. When it finishes the board is redrawn, if a search is on.
    /// </summary>
    private async Task ReadPostersAsync()
    {
        _posterReading?.Cancel();
        var cancellation = new CancellationTokenSource();
        _posterReading = cancellation;

        var stale = _allBugs.Select(row => row.Bug)
            .Where(bug => !_posters.TryGetValue(bug.Id, out var known) || !known.IsCurrentFor(bug))
            .DistinctBy(bug => bug.Id)
            .ToList();

        if (stale.Count == 0)
        {
            return;
        }

        SetReadingPosters(true);
        using var gate = new SemaphoreSlim(PosterReadsAtOnce);

        async Task ReadOne(BugSummary bug)
        {
            await gate.WaitAsync(cancellation.Token);
            try
            {
                var comments = await _client.GetCommentsAsync(bug.Id, cancellation.Token);
                if (!cancellation.IsCancellationRequested)
                {
                    RememberPosters(bug, comments);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One thread that can't be read costs only its own names.
            }
            finally
            {
                gate.Release();
            }
        }

        try
        {
            await Task.WhenAll(stale.Select(ReadOne));
        }
        catch (OperationCanceledException)
        {
            return; // a newer list took over, and with it the reading
        }

        if (!cancellation.IsCancellationRequested)
        {
            SetReadingPosters(false);
            if (_duplicatesChanged)
            {
                OnDuplicatesChanged(); // redraws the board, which a search needed anyway
            }
            else if (_searchTerms.Count > 0)
            {
                ApplyTagFilter();
            }
        }
    }

    private void SetReadingPosters(bool reading)
    {
        IsReadingPosters = reading;
        OnPropertyChanged(nameof(IsReadingPosters));

        if (HasSearched && _searchTerms.Count > 0)
        {
            StatusText = BuildStatusText(Bugs.Count, _allBugs.Count);
        }
    }

    /// <summary>
    /// The names of everyone who wrote in the thread, and the reports its comments link to. A line
    /// that only records a tag change isn't a post, so changing a report's tags doesn't make someone
    /// one of its posters.
    /// </summary>
    private void RememberPosters(BugSummary bug, IReadOnlyList<BugComment> comments)
    {
        var links = new HashSet<string>(StringComparer.Ordinal);
        foreach (var comment in comments)
        {
            links.UnionWith(BbCode.BugIds(comment.Comment));
        }

        links.Remove(bug.Id);
        var before = _posters.TryGetValue(bug.Id, out var known) ? known.Links : new HashSet<string>();

        var names = comments
            .Where(comment => !string.IsNullOrWhiteSpace(comment.Comment) || comment.Images is { Count: > 0 })
            .Select(comment => comment.Author?.Trim() ?? string.Empty)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _posters[bug.Id] = new Posters(bug.NumPosts, bug.LastPost, names, links);

        if (!before.SetEquals(links))
        {
            OnThreadLinksChanged(bug.Id, before, links);
        }

        RememberDuplicate(bug.Id, comments);
    }

    /// <summary>Everyone known to have posted in the report; empty until its thread has been read.</summary>
    public IReadOnlyList<string> PostersOf(string bugId) =>
        _posters.TryGetValue(bugId, out var known) ? known.Names : Array.Empty<string>();

    /// <summary>
    /// First paint: the open list and the tag vocabulary at the same time, since neither waits on
    /// the other and the window has two regions to fill.
    /// </summary>
    public async Task StartAsync()
    {
        var account = Account.StartAsync();
        var vocabulary = LoadTagVocabularyAsync();
        await SearchAsync();
        await vocabulary;
        await account;
    }

    /// <summary>The OAuth sign-in the settings panel edits; every API call is signed with it once it works.</summary>
    public AccountViewModel Account { get; }

    /// <summary>
    /// Loads the tracker's tag vocabulary, which feeds both halves of the toolbar: the <c>App / *</c>
    /// quick filters, and the categories the board can group by. A failure costs the named buttons and
    /// the vocabulary's ordering of the columns — the uncategorized button and the categories spelled
    /// by the loaded reports' own tags still work, so no error line is raised for a call the app can
    /// do without.
    /// </summary>
    private async Task LoadTagVocabularyAsync()
    {
        try
        {
            var tags = await _client.GetTagsAsync();
            foreach (var tag in tags.Where(tag => !string.IsNullOrWhiteSpace(tag.Name) && !string.IsNullOrWhiteSpace(tag.Id)))
            {
                _tagIds[tag.Name.Trim()] = tag.Id.Trim();
            }

            foreach (var name in tags
                         .Select(tag => tag.Name?.Trim() ?? string.Empty)
                         .Where(name => name.Length > 0)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _tagNames.Add(name);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Leave the vocabulary empty; everything downstream has a fallback for that. Any failure,
            // not just an API one: StartAsync awaits this, and an escape would crash the window.
        }

        RefreshGroupCategories();
        SetAppTagButtons(AppTagNames());
    }

    /// <summary>The choices worth remembering for next time: the board's axis and the pressed quick filter.</summary>
    public UserSettings CaptureSettings(UserSettings? basedOn = null) => (basedOn ?? new UserSettings()) with
    {
        GroupBy = GroupCategory,
        AppFilter = _activeTagButton switch
        {
            null => null,
            { IsUncategorized: true } => UserSettings.UncategorizedFilter,
            var button => button.TagName,
        },
        Focus = _focusFilters.Count == 0 ? null : _focusFilters.Select(focus => focus.Serialize()).ToList(),
        HiddenCategories = HiddenCategories,
        TokenEndpoint = Account.TokenEndpointSetting,
        TranslationBaseUrl = Translation.BaseUrlSetting,
        VirtualTags = _virtualTags.Count == 0 ? null : _virtualTags,
        ShowDuplicates = ShowDuplicates ? true : null,
        TranslationModel = Translation.ModelSetting,
        ColumnOrder = _columnOrders.Count == 0
            ? null
            : _columnOrders.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToList(), StringComparer.OrdinalIgnoreCase),
    };

    /// <summary>The <c>App / *</c> names from the vocabulary, which is all the quick filters care about.</summary>
    private IReadOnlyList<string> AppTagNames() => _tagNames
        .Where(name => name.StartsWith(AppTagButtonViewModel.AppTagPrefix, StringComparison.OrdinalIgnoreCase))
        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>
    /// Every tag name worth knowing: the vocabulary in its own order, then anything a loaded report
    /// carries that the vocabulary never mentioned, alphabetically. Reports win over a stale
    /// vocabulary, and a tag nobody has used yet still earns a place in the category picker.
    /// </summary>
    private IEnumerable<string> KnownTagNames()
    {
        var names = new List<string>(_tagNames);
        var seen = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

        // Virtual tags in the order their values were given, which is their columns' order.
        foreach (var label in _virtualTags.SelectMany(definition => definition.Labels))
        {
            if (seen.Add(label))
            {
                names.Add(label);
            }
        }
        var extras = new List<string>();

        foreach (var row in _allBugs)
        {
            foreach (var label in row.Bug.Tags?.Select(tag => tag.Label?.Trim() ?? string.Empty) ?? Array.Empty<string>())
            {
                if (label.Length > 0 && seen.Add(label))
                {
                    extras.Add(label);
                }
            }
        }

        extras.Sort(StringComparer.OrdinalIgnoreCase);
        names.AddRange(extras);

        return names;
    }

    /// <summary>
    /// The group a tag belongs to: <c>Skill / Blitz</c> is in <c>Skill</c>, <c>Fixed In / 4.31.1</c> is
    /// in <c>Fixed In</c>. A label with no separator is a category of its own.
    /// </summary>
    public static string CategoryOf(string tagName)
    {
        var separator = tagName.IndexOf(CategorySeparator, StringComparison.Ordinal);
        return separator > 0 ? tagName[..separator].Trim() : tagName.Trim();
    }

    /// <summary>
    /// The tag without the category in front of it: <c>Skill / Take Root</c> becomes <c>Take Root</c>.
    /// A board grouped by Skill says so above the columns, so repeating it on every heading does not.
    /// </summary>
    public static string WithoutCategory(string tagName)
    {
        var separator = tagName.IndexOf(CategorySeparator, StringComparison.Ordinal);
        return separator > 0 ? tagName[(separator + CategorySeparator.Length)..].Trim() : tagName.Trim();
    }

    /// <summary>
    /// Fills the axis picker without disturbing what someone has chosen in it, and settles the
    /// starting axis — <c>App</c> as soon as it is known to exist, whatever is known until then.
    /// </summary>
    private void RefreshGroupCategories()
    {
        // Status is always on offer: it comes from the reports themselves, so it doesn't wait on the
        // vocabulary call and survives a board whose reports carry no tags at all.
        if (!GroupCategories.Contains(StatusAxis, StringComparer.OrdinalIgnoreCase))
        {
            InsertCategory(StatusAxis);
        }

        var categories = KnownTagNames()
            .Select(CategoryOf)
            .Where(name => name.Length > 0 && !IsAppCategory(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var category in categories)
        {
            if (!CategoryToggles.Any(toggle => string.Equals(toggle.Name, category, StringComparison.OrdinalIgnoreCase)))
            {
                InsertToggle(category);
            }

            if (!_hiddenCategories.Contains(category) && !GroupCategories.Contains(category, StringComparer.OrdinalIgnoreCase))
            {
                InsertCategory(category);
            }
        }

        // The starting axis is a preference, not a race. The report list and the tag vocabulary are
        // fetched at the same time, so whichever reply lands first is the one that gets to name the
        // categories — which would make the opening board depend on network timing. Until somebody
        // chooses a category, an appearance of the preferred one wins, and a fallback keeps its place
        // only until then.
        if (_categoryChosen)
        {
            return;
        }

        var preferred = GroupCategories.FirstOrDefault(category =>
                            string.Equals(category, _preferredCategory, StringComparison.OrdinalIgnoreCase))
                        ?? GroupCategories.FirstOrDefault(category =>
                            string.Equals(category, StatusAxis, StringComparison.OrdinalIgnoreCase));

        if (preferred is null)
        {
            return;
        }

        // Only the preferred category itself counts as settled; a stand-in stays provisional.
        _categoryChosen = string.Equals(preferred, _preferredCategory, StringComparison.OrdinalIgnoreCase);

        if (!string.Equals(preferred, GroupCategory, StringComparison.OrdinalIgnoreCase))
        {
            _settingDefaultCategory = true;
            try
            {
                GroupCategory = preferred;
            }
            finally
            {
                _settingDefaultCategory = false;
            }
        }
    }

    private void InsertToggle(string category)
    {
        var index = 0;

        while (index < CategoryToggles.Count && string.Compare(CategoryToggles[index].Name, category, StringComparison.OrdinalIgnoreCase) < 0)
        {
            index++;
        }

        CategoryToggles.Insert(index, new CategoryToggleViewModel(category, !_hiddenCategories.Contains(category), OnCategoryToggled));
    }

    private void OnCategoryToggled(CategoryToggleViewModel toggle) => SetCategoryHidden(toggle.Name, !toggle.IsShown);

    /// <summary>
    /// Takes a category out of the Group by picker, or puts it back. Hiding the axis the board is on
    /// moves the board to Status first, so the picker never shows a choice it no longer lists.
    /// </summary>
    public void SetCategoryHidden(string category, bool hidden)
    {
        // Kept in the tracker's own spelling, whatever case the caller used.
        category = category.Trim();
        category = CategoryToggles.FirstOrDefault(toggle => string.Equals(toggle.Name, category, StringComparison.OrdinalIgnoreCase))?.Name ?? category;
        if (category.Length == 0 || string.Equals(category, StatusAxis, StringComparison.OrdinalIgnoreCase) || IsAppCategory(category))
        {
            return;
        }

        if (hidden)
        {
            if (!_hiddenCategories.Add(category))
            {
                return;
            }

            if (string.Equals(GroupCategory, category, StringComparison.OrdinalIgnoreCase))
            {
                GroupCategory = StatusAxis;
            }

            var listed = GroupCategories.FirstOrDefault(name => string.Equals(name, category, StringComparison.OrdinalIgnoreCase));
            if (listed is not null)
            {
                GroupCategories.Remove(listed);
            }
        }
        else
        {
            if (!_hiddenCategories.Remove(category))
            {
                return;
            }

            var known = CategoryToggles.FirstOrDefault(toggle => string.Equals(toggle.Name, category, StringComparison.OrdinalIgnoreCase));
            if (known is not null && !GroupCategories.Contains(known.Name, StringComparer.OrdinalIgnoreCase))
            {
                InsertCategory(known.Name);
            }
        }

        // Keep the tick box in step when the change came from code rather than the box itself.
        var box = CategoryToggles.FirstOrDefault(toggle => string.Equals(toggle.Name, category, StringComparison.OrdinalIgnoreCase));
        if (box is not null && box.IsShown == hidden)
        {
            box.IsShown = !hidden;
        }

        OnPropertyChanged(nameof(HiddenCategories));
        RebuildDetailFields();
    }

    /// <summary>Keeps the picker alphabetical as categories turn up, instead of appending in arrival order.</summary>
    private void InsertCategory(string category)
    {
        var index = 0;

        while (index < GroupCategories.Count && string.Compare(GroupCategories[index], category, StringComparison.OrdinalIgnoreCase) < 0)
        {
            index++;
        }

        GroupCategories.Insert(index, category);
    }

    /// <summary>Every tag in the chosen category, vocabulary order first: these are the columns.</summary>
    private IEnumerable<string> CategoryTagNames(string category) => KnownTagNames()
        .Where(name => string.Equals(CategoryOf(name), category, StringComparison.OrdinalIgnoreCase))
        .ToList();
}
