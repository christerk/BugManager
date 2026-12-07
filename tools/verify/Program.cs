using System.Collections.Concurrent;
using System.Net;
using System.Text;
using BugManager.Models;
using BugManager.Services;
using BugManager.ViewModels;

namespace Verify;

/// <summary>
/// Checks the parts of BugManager that don't need a XAML runtime: the JSON plumbing, the HTTP
/// client's error handling, the BBCode parser and the view-model flow. A local HTTP listener replays
/// the API responses captured in <c>fixtures/</c>, so nothing here touches fumbbl.com.
/// </summary>
/// <remarks>
/// See README.md, "Verifying without Windows", for the command to run it. WinUI cannot be compiled outside
/// Windows, which is why the app was split so that models, the API client, the BBCode parser and
/// the view models have no WinUI dependency at all — those are exactly the files this project
/// compiles, and the XAML layer is thin in comparison. A non-zero exit code means a check failed.
/// </remarks>
public static class Program
{
    private static int _checks;
    private static int _failures;
    private static string _searchMode = "ok";
    private static string _tagsMode = "ok";
    private static string _lastMethod = string.Empty;

    /// <summary>The Authorization header of the last bug-API request, or null when it had none.</summary>
    private static string? _lastAuthorization;

    /// <summary>How many tokens the fake token endpoint has issued; each is <c>tok-{n}</c>.</summary>
    private static int _tokensIssued;

    /// <summary>Every comments request the fake server has answered, for the poster-reading checks.</summary>
    private static int _commentReads;

    /// <summary>The last token request's body; <c>_lastBody</c> moves on with every request, background ones included.</summary>
    private static string _lastTokenBody = string.Empty;

    /// <summary>The fake translation server: how it answers, how often it was asked, and the last request.</summary>
    private static string _llmMode = "ok";
    private static int _llmRequests;
    private static string _lastLlmBody = string.Empty;
    private static string? _lastLlmAuth;

    /// <summary>A token the fake bug API answers 401 to, as if it had been revoked.</summary>
    private static string? _rejectedToken;

    /// <summary>Every write the fake API received: path, form body, Authorization header.</summary>
    private static readonly List<(string Path, string Body, string? Authorization)> _writes = new();

    /// <summary>"ok", or "error" for writes refused with the API's own error string.</summary>
    private static string _writeMode = "ok";

    /// <summary>Threads served for reports the switch has no fixture for, by id.</summary>
    private static readonly ConcurrentDictionary<string, string> _threads = new();

    /// <summary>While on, comments posted to a report come back in its thread, as on FUMBBL.</summary>
    private static bool _echoComments;

    private static readonly ConcurrentDictionary<string, List<string>> _posted = new();

    /// <summary>Reports whose writes are refused, for a close that only partly goes through.</summary>
    private static readonly ConcurrentDictionary<string, bool> _failWritesFor = new();

    /// <summary>Picture uploads the fake received: content type and body (multipart, read as text).</summary>
    private static readonly List<(string ContentType, string Body, string? Authorization)> _uploads = new();

    /// <summary>"ok" answers with a new id (a JSON number), "error" refuses, "html" answers with a page.</summary>
    private static string _uploadMode = "ok";

    private static int _uploadIds = 7000;

    private const string TestClientId = "good-id";
    private const string TestClientSecret = "good secret:with/odd+chars";
    private static string _lastBody = string.Empty;

    public static int Main()
    {
        // The client appends command paths to this, so it needs the api/bug/ prefix, not just the
        // listener root.
        var root = "http://127.0.0.1:18077/api/bug/";
        var listener = new HttpListener();
        // The whole api/ tree, not just api/bug/: sign-in lives at api/oauth/ and api/coach/.
        listener.Prefixes.Add("http://127.0.0.1:18077/api/");
        listener.Start();
        var loop = Task.Run(() => ServeAsync(listener));

        try
        {
            // These wait for a reply by blocking the thread, so they run while there is no context
            // for their continuations to come back to — see UiThread.
            ClientTests(root);

            // The view model needs one thread under it, so the checks get one.
            using var uiThread = new UiThread();
            SynchronizationContext.SetSynchronizationContext(uiThread);
            try
            {
                uiThread.Run(async () =>
                {
                    await ViewModelTests(root);
                    await TagButtonTests(root);
                    await BoardTests(root);
                    await HiddenCategoryTests(root);
                    await SettingsTests(root);
                    await FocusTests(root);
                    await AuthTests(root);
                    await EditTests(root);
                    await ColumnOrderTests(root);
                    await SearchTests(root);
                    await LinkNavigationTests(root);
                    await TranslationTests(root);
                    await LinkGraphTests(root);
                    await CommentTests(root);
                    await VirtualTagTests(root);
                    await DuplicateTests(root);
                    await SavedViewTests(root);
                    return true;
                });
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }

            ParserTests();
            LinkTests();
            FormatTests();
        }
        finally
        {
            listener.Stop();
        }

        Console.WriteLine();
        Console.WriteLine($"{_checks - _failures}/{_checks} checks passed");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// The queue the checks' continuations come back to, so every one of them runs on the thread
    /// that started the work — which is what the app's UI thread does for the real view model.
    /// </summary>
    /// <remarks>
    /// <see cref="MainViewModel"/> documents that its collections are only touched from the thread it
    /// was created on, and it needs that: the report list and the tag vocabulary are fetched at the
    /// same time, and both replies rebuild the categories and the board. In the app the captured sync
    /// context puts both replies back on the UI thread, so they take turns. A console process has no
    /// such context, so each reply resumed on whichever thread-pool thread served it and rebuilt the
    /// same board twice at once — intermittently a board with two <c>Ungrouped</c> columns, or a
    /// <c>List</c> copied while the vocabulary was still being added to it. The bug was in the harness,
    /// which was testing a threading situation the app never gets into; one thread here, one thread
    /// there, and the checks are about the app again.
    /// </remarks>
    private sealed class UiThread : SynchronizationContext, IDisposable
    {
        /// <summary>How long the loop waits for a continuation before looking at the work again.</summary>
        private const int PollMilliseconds = 5;

        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        private readonly int _ownerThread = Environment.CurrentManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public override SynchronizationContext CreateCopy() => this;

        /// <summary>
        /// Async code posts rather than sends, so this only has to cover a callback arriving from the
        /// loop itself, which runs straight away. From another thread it would have to wait for the
        /// loop, and the loop is the thing waiting on the work — so it says so instead of deadlocking.
        /// </summary>
        public override void Send(SendOrPostCallback d, object? state)
        {
            if (Environment.CurrentManagedThreadId == _ownerThread)
            {
                d(state);
                return;
            }

            throw new InvalidOperationException("Work already queued to the check thread cannot be sent to it.");
        }

        /// <summary>
        /// Runs <paramref name="work"/> on the calling thread, then everything it posts, until it
        /// finishes. Whatever it threw, if anything, is rethrown here.
        /// </summary>
        public T Run<T>(Func<Task<T>> work)
        {
            var running = work(); // as far as its first await

            while (!running.IsCompleted)
            {
                // The timeout, rather than a plain Take, is what lets the loop notice the work
                // finishing while no continuation is queued — which is most of the time, since the
                // waits in between are the listener's.
                if (_queue.TryTake(out var item, PollMilliseconds))
                {
                    item.Callback(item.State);
                }
            }

            return running.GetAwaiter().GetResult();
        }

        public void Dispose() => _queue.Dispose();
    }

    // ---------------------------------------------------------------- client + models

    private static void ClientTests(string root)
    {
        Console.WriteLine("== client against replayed API responses ==");
        var client = new FumbblBugClient(apiRoot: root);

        var bugs = Run(client.SearchAsync(string.Empty));
        Check(bugs.Count == 6, "search returns 6 reports", bugs.Count.ToString());
        Check(_lastMethod == "POST", "search uses POST", _lastMethod);
        Check(_lastBody == "tag=", "empty tag posts tag= field", _lastBody);

        var first = bugs[0];
        Check(first.Id == "4692", "first id", first.Id);
        Check(first.Status == "needinfo", "first status", first.Status ?? "null");
        Check(first.Score == 0, "score read from string", first.Score.ToString());
        Check(first.ReportDate?.ToString("yyyy-MM-dd HH:mm:ss") == "2026-09-14 16:08:22", "reportDate parsed", first.ReportDate?.ToString("s") ?? "null");
        Check(first.Tags is { Count: 1 } && first.Tags[0].Label == "App / FFB", "tag label from positional array", first.Tags?[0].Label ?? "none");
        Check(first.Tags![0].Id is null, "search tags have no id", first.Tags[0].Id ?? "null");
        Check(first.NumPosts == 6 && first.LastPost == 4164, "numeric fields", first.NumPosts + "/" + first.LastPost);
        Check(bugs[2].Ref == "1221179952465344", "ref keyword property", bugs[2].Ref ?? "null");
        Check(bugs[1].Ref is null, "null ref stays null", bugs[1].Ref ?? "null");
        Check(bugs[3].Score == -1, "negative score", bugs[3].Score.ToString());
        Check(bugs[1].Tags is { Count: 2 }, "two tags", bugs[1].Tags?.Count.ToString() ?? "null");
        Check(bugs[5].Tags is { Count: 0 }, "empty tag array", bugs[5].Tags?.Count.ToString() ?? "null");
        Check(bugs[5].Text!.Contains("🔥"), "unicode survives", Snip(bugs[5].Text!));
        Check(bugs.All(b => b.Title is not null), "all titles present", string.Empty);
        Check(bugs.All(b => b.ReportDate is not null), "all dates parsed", string.Empty);

        CheckThrows(() => client.GetCommentsAsync("500"), "HTTP 500 with an empty body is an error", "HTTP 500");

        Run(client.SearchAsync("App / FFB"));
        Check(!_lastBody.Contains(' '), "tag body contains no raw space", _lastBody);
        Check(Decoded(_lastBody) == "App / FFB", "tag is form-urlencoded and round-trips", _lastBody + " -> " + Decoded(_lastBody));

        var details = Run(client.GetDetailsAsync("4692"));
        Check(details.Id == "4692" && details.Author == "14843", "details author id", details.Author ?? "null");
        Check(details.Tags is { Count: 1 } && details.Tags[0].Id == "162", "details tag id from third slot", details.Tags?[0].Id ?? "none");
        Check(details.Title == "Reroll that wasnt there", "details title", details.Title ?? "null");

        var comments = Run(client.GetCommentsAsync("4692"));
        Check(comments.Count == 6, "six comments", comments.Count.ToString());
        Check(comments[0].Author == "iena" && comments[0].AuthorId == "14843", "comment author", comments[0].Author ?? "null");
        Check(comments[0].Date?.Hour == 16, "comment date parsed", comments[0].Date?.ToString("s") ?? "null");
        Check(comments[0].Comment!.Contains('\n'), "newlines kept in body", string.Empty);
        var attachments = comments[2].Images;
        Check(attachments is { Count: 1 } && attachments[0] == 784139, "image id", attachments?.Count.ToString() ?? "null");
        Check(comments[3].Note == "Added tags: App / FFB", "system note", comments[3].Note ?? "null");
        Check(comments[3].Comment == "", "note entries have empty comment", comments[3].Comment ?? "null");
        Check(comments[3].Images is { Count: 0 }, "empty image array", comments[3].Images?.Count.ToString() ?? "null");
        Check(comments[5].Images is { Count: 2 }, "two images", comments[5].Images?.Count.ToString() ?? "null");
        Check(comments[5].Comment!.Contains("[url="), "BBCode present in real data", Snip(comments[5].Comment!));

        Check(Run(client.GetCommentsAsync("999")).Count == 0, "empty body reads as no comments", string.Empty);
        Check(Run(client.GetCommentsAsync("1")).Count == 0, "empty json array reads as no comments", string.Empty);

        _searchMode = "error";
        CheckThrows(() => client.SearchAsync(string.Empty), "search error string surfaces as FumbblApiException", "Must supply a command");
        _searchMode = "html";
        CheckThrows(() => client.GetDetailsAsync("888"), "HTML reply is reported, not parsed", "HTML page");
        _searchMode = "malformed";
        CheckThrows(() => client.SearchAsync(string.Empty), "truncated JSON is reported", "Couldn't read the reply");
        _searchMode = "ok";
        CheckThrows(() => client.GetCommentsAsync("888"), "malformed comment list is reported", "Couldn't read the reply");

        // The tag vocabulary: ordinary objects with string ids, unlike the positional arrays tags
        // arrive as when attached to a report.
        var vocabulary = Run(client.GetTagsAsync());
        Check(vocabulary.Count == 112, "tags endpoint returns the vocabulary", vocabulary.Count.ToString());
        Check(_lastBody.Length == 0, "tags posts an empty body", _lastBody);
        Check(vocabulary.All(t => t.Id.Length > 0 && t.Name.Length > 0), "every tag has an id and a name", string.Empty);
        Check(vocabulary.Count(t => t.Name.StartsWith("App / ", StringComparison.Ordinal)) == 3, "three App tags", string.Empty);
        Check(vocabulary.Single(t => t.Id == "162").Name == "App / FFB", "App / FFB id", vocabulary.Single(t => t.Id == "162").Name);
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- view model

    private static async Task ViewModelTests(string root)
    {
        Console.WriteLine("== MainViewModel flow ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));

        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "?");

        await vm.SearchCommand.ExecuteAsync(null);

        Check(vm.Bugs.Count == 6, "board filled", vm.Bugs.Count.ToString());
        Check(vm.StatusText == "6 open reports", "status text", vm.StatusText);
        Check(!vm.HasNoResults, "no-results hidden when there are results", vm.HasNoResults.ToString());
        Check(!vm.HasError && !vm.IsSearching, "flags settled after a good search", vm.ErrorMessage);

        // A search fills the board and asks for nothing else: no selection, no pane, no detail calls.
        Check(vm.SelectedBug is null && !vm.IsDetailOpen, "a search opens nothing", (vm.SelectedBug?.Id ?? "none") + "/" + vm.IsDetailOpen);
        Check(!vm.HasDetail && vm.Comments.Count == 0, "nothing is fetched for a report nobody opened", vm.HasDetail + "/" + vm.Comments.Count);

        // Clicking a card is what opens the pane and starts the two detail calls.
        vm.Bugs[0].SelectCommand.Execute(null);
        Check(vm.IsDetailOpen && vm.SelectedBug?.Id == "4692", "clicking a card opens the pane", vm.IsDetailOpen + "/" + (vm.SelectedBug?.Id ?? "none"));
        Check(vm.Bugs[0].IsSelected && vm.Bugs.Skip(1).All(row => !row.IsSelected), "the open card wears the ring", string.Empty);
        Check(vm.Bugs[3].ScoreLabel == "-1" && vm.Bugs[1].ScoreLabel == "+1", "card score labels", vm.Bugs[3].ScoreLabel + "/" + vm.Bugs[1].ScoreLabel);
        Check(vm.Bugs[0].PostsLabel == "6 comments", "card comment count", vm.Bugs[0].PostsLabel);
        Check(vm.Bugs[2].PostsLabel == "1 comment", "singular comment label", vm.Bugs[2].PostsLabel);
        Check(vm.Bugs[1].TagsText.Contains("Nurgle's Rot"), "card tags text", vm.Bugs[1].TagsText);
        Check(vm.Bugs[5].TagsText == "no tags", "no tags fallback", vm.Bugs[5].TagsText);
        Check(vm.Bugs[0].WebUrl == "https://fumbbl.com/p/bugs?id/4692", "card web url", vm.Bugs[0].WebUrl);
        Check(vm.Bugs[2].ReferenceLabel.Contains("1221179952465344"), "card reference label", vm.Bugs[2].ReferenceLabel);
        Check(vm.Bugs[0].ReportedLabel.Contains("2026-09-14"), "card date", vm.Bugs[0].ReportedLabel);
        Check(vm.Bugs[0].StatusLabel == "Needs info", "card status word", vm.Bugs[0].StatusLabel);

        // The detail pane fills in from two endpoints after the row is shown.
        // Six entries come back, but the first is the report itself (search carries it too), so it
        // becomes the written report and the thread starts at the reply.
        await WaitUntil(() => vm.Comments.Count == 5, "comments reach the thread");
        Check(vm.DetailReporter == "reported by iena", "reporter taken from first comment", vm.DetailReporter);
        Check(vm.DetailMeta.Contains("4 comments"), "the meta line counts written replies, not the report or tag changes", vm.DetailMeta);
        Check(!vm.HasNoComments, "a thread with replies is not empty", string.Empty);
        Check(vm.Comments.All(c => !c.Body.StartsWith("Hello,")), "the report is not repeated in the thread", vm.Comments[0].Body);
        Check(vm.DetailBody.Contains("Hello,\non this game") && vm.DetailBody.Contains("thanks for your time"), "the written report is the opening comment's own copy, line breaks and all", Snip(vm.DetailBody));
        Check(vm.DetailBody.Contains("skink"), "report body carries the whole report", Snip(vm.DetailBody));
        Check(!vm.HasDetailImages && vm.DetailImages.Count == 0, "a report with no attachments shows no thumbnails", vm.DetailImages.Count.ToString());
        Check(vm.DetailTagsText == "App / FFB", "tags refined by the details call", vm.DetailTagsText);
        Check(vm.DetailMeta == "reported by iena  ·  4 comments  ·  filed 2026-09-14", "one meta line: reporter, replies, date — no score or ref", vm.DetailMeta);
        Check(!vm.IsDetailBusy, "detail busy flag cleared", vm.IsDetailBusy.ToString());
        Check(vm.HasDetail && !vm.HasNoComments, "empty-thread message suppressed", vm.HasDetail + "/" + vm.HasNoComments);
        Check(vm.DetailUri?.ToString() == "https://fumbbl.com/p/bugs?id/4692", "detail uri for the hyperlink", vm.DetailUri?.ToString() ?? "null");
        Check(vm.Comments[1].HasImages && vm.Comments[1].Images[0].Label == "image 784139", "attachment label", vm.Comments[1].Images[0].Label);
        Check(vm.Comments[1].Images[0].ImageUri.ToString() == "https://fumbbl.com/i/784139", "attachment loads from /i/{id}", vm.Comments[1].Images[0].ImageUri.ToString());
        Check(vm.Comments[4].Images.Count == 2, "every attachment gets a thumbnail", vm.Comments[4].Images.Count.ToString());
        Check(!vm.IsImageViewerOpen, "viewer starts shut", string.Empty);
        vm.Comments[1].Images[0].ViewCommand.Execute(null);
        Check(vm.IsImageViewerOpen && vm.ViewedImage?.ImageId == 784139, "clicking a thumbnail enlarges that image", vm.ViewedImage?.Label ?? "null");
        vm.CloseImageCommand.Execute(null);
        Check(!vm.IsImageViewerOpen && vm.HasDetail, "closing the viewer leaves the report open", vm.IsImageViewerOpen + "/" + vm.HasDetail);
        vm.Comments[1].Images[0].ViewCommand.Execute(null);
        Check(vm.Comments[2].IsNote && !vm.Comments[2].HasBody, "note row renders as a note", vm.Comments[2].IsNote + "/" + vm.Comments[2].HasBody);
        Check(vm.Comments[0].IsFirst && !vm.Comments[0].IsNote, "the first reply leads the thread", string.Empty);
        Check(vm.Comments[0].AuthorLine == "iena  ·  2026-09-15 13:47", "author line", vm.Comments[0].AuthorLine);
        Check(vm.DetailReporter == "reported by iena", "the reporter still comes from the opening comment", vm.DetailReporter);
        Check(vm.Comments[1].Body.Contains("[b]"), "comment body keeps raw BBCode", Snip(vm.Comments[1].Body));

        // Selection switches the pane immediately, from row data.
        vm.SelectedBug = vm.Bugs[1];
        await Task.Delay(30);
        Check(vm.DetailTitle == vm.Bugs[1].Title, "detail title follows the row", Snip(vm.DetailTitle));
        Check(vm.DetailId == "#4490", "detail id follows the row", vm.DetailId);
        Check(vm.DetailWebUrl.EndsWith("id/4490"), "detail link follows the row", vm.DetailWebUrl);
        Check(!vm.IsImageViewerOpen, "another report shuts the image viewer", string.Empty);

        // A stale reply (bug 4490 is served slowly by the harness) must not overwrite a newer
        // selection once it finally arrives.
        vm.SelectedBug = vm.Bugs[1];
        await Task.Delay(10);
        vm.SelectedBug = vm.Bugs[0];
        await Task.Delay(900);
        Check(vm.SelectedBug?.Id == "4692" && vm.DetailTitle == vm.Bugs[0].Title, "selection settled on the last row", vm.DetailTitle);
        Check(vm.Comments.Count == 5, "thread belongs to the current row", vm.Comments.Count.ToString());
        Check(vm.Comments.All(c => c.Author != "slowauthor"), "slow reply from the previous selection was dropped", string.Join(",", vm.Comments.Select(c => c.Author)));
        Check(!vm.IsDetailBusy, "busy flag settled", vm.IsDetailBusy.ToString());

        vm.SelectedBug = null;
        await Task.Delay(50);
        Check(!vm.HasDetail && vm.Comments.Count == 0 && vm.DetailTitle.Length == 0, "deselecting clears the pane", vm.HasDetail + "/" + vm.Comments.Count);

        // Closing the pane from its own button shuts it and takes the ring off the card.
        vm.Bugs[0].SelectCommand.Execute(null);
        Check(vm.IsDetailOpen && vm.Bugs[0].IsSelected, "reopened by another click", vm.IsDetailOpen + "/" + vm.Bugs[0].IsSelected);
        vm.CloseDetailCommand.Execute(null);
        Check(!vm.IsDetailOpen && vm.SelectedBug is null, "the close button shuts the pane", vm.IsDetailOpen + "/" + (vm.SelectedBug?.Id ?? "none"));
        Check(vm.Bugs.All(row => !row.IsSelected), "no card is marked once it is shut", string.Empty);
        vm.Bugs[0].SelectCommand.Execute(null);

        // Error path.
        _searchMode = "error";
        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.HasError && vm.ErrorMessage.Contains("Must supply a command"), "search error shown in the window", Snip(vm.ErrorMessage));
        Check(vm.StatusText == "Search failed", "status text on failure", vm.StatusText);
        Check(!vm.IsSearching, "busy flag cleared on failure", vm.IsSearching.ToString());
        Check(raised.Contains("HasError"), "HasError raises PropertyChanged", string.Empty);
        _searchMode = "ok";

        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.Bugs.Count == 6 && vm.SelectedBug?.Id == "4692", "selection survives a refresh", vm.SelectedBug?.Id ?? "null");
        Check(!vm.HasError, "error clears after a good search", vm.ErrorMessage);

        // Empty result set.
        _searchMode = "none";
        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.Bugs.Count == 0 && vm.HasNoResults, "empty search says so", vm.HasNoResults.ToString());
        Check(vm.StatusText == "0 open reports", "zero-count status text", vm.StatusText);
        Check(!vm.HasDetail, "detail pane cleared with the list", vm.HasDetail.ToString());
        _searchMode = "ok";
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- quick filters

    /// <summary>
    /// The top-bar App-tag buttons. The fixtures hold six reports: three tagged App / FFB, two
    /// App / Website, and one with no tags at all, so every button has something to say.
    /// </summary>
    /// <summary>What is remembered between runs, and the text sizes the settings panel moves.</summary>
    private static async Task SettingsTests(string root)
    {
        Console.WriteLine("== settings ==");

        // The file: a round trip, and a missing or corrupt file reading as defaults.
        var dir = Path.Combine(Path.GetTempPath(), "bugmanager-verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            Check(store.Load() == new UserSettings(), "no file reads as defaults", string.Empty);
            var saved = new UserSettings { GroupBy = "Status", AppFilter = "App / FFB", BoardTextSize = 18, ReadingTextSize = 20 };
            Check(store.Save(saved) && store.Load() == saved, "settings survive a save and load", File.ReadAllText(store.Path));
            Check(!File.Exists(store.Path + ".tmp"), "no temporary file left behind", string.Empty);
            File.WriteAllText(store.Path, "{ not json");
            Check(store.Load() == new UserSettings(), "a corrupt file reads as defaults", string.Empty);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        // Text sizes: clamped, and every derived size follows its base.
        var type = new TypeScale();
        var changed = new List<string>();
        type.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);
        type.BoardSize = 18;
        Check(type.CardTitle == 19 && type.CardMeta == 16 && type.ColumnHeader == 18, "board sizes follow the board base", $"{type.CardTitle}/{type.CardMeta}/{type.ColumnHeader}");
        Check(type.ColumnWidth == 384, "columns widen with the board text", type.ColumnWidth.ToString());
        Check(changed.Contains(nameof(TypeScale.CardTitle)) && changed.Contains(nameof(TypeScale.BoardSizeLabel)), "derived sizes are announced by name", string.Join(",", changed));
        Check(type.Reading == TypeScale.DefaultSize, "the reading size is a separate knob", type.Reading.ToString());
        type.ReadingSize = 99;
        Check(type.ReadingSize == TypeScale.MaxSize && type.DetailTitle == Math.Round(TypeScale.MaxSize * 26 / 15), "sizes are clamped", type.ReadingSize.ToString());
        type.ReadingSize = 16.6;
        Check(type.ReadingSize == 17, "sizes snap to whole pixels", type.ReadingSize.ToString());
        type.Apply(null, 13);
        Check(type.BoardSize == 18 && type.ReadingSize == 13, "applying keeps what wasn't remembered", type.BoardSize + "/" + type.ReadingSize);
        type.Reset();
        Check(type.BoardSize == TypeScale.DefaultSize && type.ReadingSize == TypeScale.DefaultSize && type.CardTitle == 16, "reset goes back to the shipped sizes", type.CardTitle.ToString());

        // A remembered axis and quick filter: the board starts on them.
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { GroupBy = "Status", AppFilter = "App / FFB" });
        await vm.StartAsync();
        Check(vm.GroupCategory == "Status", "the remembered axis is restored", vm.GroupCategory ?? "null");
        Check(vm.AppTagButtons.Single(b => b.IsSelected).TagName == "App / FFB", "the remembered quick filter is pressed", string.Join(",", vm.AppTagButtons.Where(b => b.IsSelected).Select(b => b.Label)));
        Check(vm.Bugs.Count == 3 && vm.StatusText == "3 of 6 open reports — App / FFB", "and narrows the board", vm.StatusText);
        Check(vm.CaptureSettings() with { HiddenCategories = null } == new UserSettings { GroupBy = "Status", AppFilter = "App / FFB" }, "what is captured is what was restored", vm.CaptureSettings().ToString());
        Check(string.Join(",", vm.CaptureSettings().HiddenCategories!) == string.Join(",", UserSettings.DefaultHiddenCategories), "nothing remembered captures the default hidden categories", string.Join(",", vm.CaptureSettings().HiddenCategories!));

        vm.GroupCategory = "Skill";
        vm.AppTagButtons.Single(b => b.IsUncategorized).IsSelected = true;
        var basedOn = new UserSettings { BoardTextSize = 17 };
        Check(vm.CaptureSettings(basedOn) with { HiddenCategories = null } == new UserSettings { GroupBy = "Skill", AppFilter = UserSettings.UncategorizedFilter, BoardTextSize = 17 }, "new choices are captured, other fields kept", vm.CaptureSettings(basedOn).ToString());
        vm.AppTagButtons.Single(b => b.IsUncategorized).IsSelected = false;
        Check(vm.CaptureSettings().AppFilter is null, "no pressed filter captures as none", vm.CaptureSettings().AppFilter ?? "null");

        var uncategorized = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { AppFilter = UserSettings.UncategorizedFilter });
        await uncategorized.StartAsync();
        Check(uncategorized.AppTagButtons.Single(b => b.IsSelected).IsUncategorized && uncategorized.Bugs.Count == 1, "a remembered Uncategorized is restored", uncategorized.Bugs.Count.ToString());
        Check(uncategorized.GroupCategory == MainViewModel.StatusAxis, "no remembered axis means Status", uncategorized.GroupCategory ?? "null");

        var oldApp = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { GroupBy = "App" });
        await oldApp.StartAsync();
        Check(oldApp.GroupCategory == MainViewModel.StatusAxis && !oldApp.GroupCategories.Contains("App"), "a remembered App axis falls back to Status", oldApp.GroupCategory ?? "null");

        // A remembered axis that no longer exists falls back to the usual preference.
        var gone = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { GroupBy = "No Such Category" });
        await gone.StartAsync();
        Check(gone.GroupCategory == "Status" || gone.GroupCategory is { Length: > 0 }, "a vanished axis still gives a board", gone.GroupCategory ?? "null");

        // Without the vocabulary there is no button to press, and a filter nothing shows as pressed
        // would narrow the board invisibly: it is dropped instead.
        _tagsMode = "error";
        try
        {
            var offline = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { AppFilter = "App / FFB" });
            await offline.StartAsync();
            Check(offline.AppTagButtons.All(b => !b.IsSelected) && offline.SearchText.Length == 0, "no vocabulary: no button is pressed and the search box stays empty", offline.SearchText);
            Check(offline.Bugs.Count == 6 && offline.CaptureSettings().AppFilter is null, "and the board shows everything", offline.Bugs.Count.ToString());
        }
        finally
        {
            _tagsMode = "ok";
        }

        Console.WriteLine();
    }

    private static async Task TagButtonTests(string root)
    {
        Console.WriteLine("== App-tag quick buttons ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await vm.StartAsync();

        var labels = vm.AppTagButtons.Select(b => b.Label).ToList();
        Check(vm.HasAppTagButtons, "button row is visible once the vocabulary arrives", vm.HasAppTagButtons.ToString());
        Check(string.Join(",", labels) == "FFB,FFBStats,Website,Uncategorized", "only App tags, prefix dropped, uncategorized last", string.Join(",", labels));
        Check(vm.AppTagButtons[0].TagName == "App / FFB" && !vm.AppTagButtons[0].IsUncategorized, "button keeps the full tag for matching", vm.AppTagButtons[0].TagName ?? "null");
        Check(vm.AppTagButtons[3].IsUncategorized && vm.AppTagButtons[3].TagName is null, "uncategorized has no tag", vm.AppTagButtons[3].TagName ?? "null");

        var counts = vm.AppTagButtons.Select(b => b.CountText).ToList();
        Check(string.Join(",", counts) == "3,0,2,1", "counts describe the loaded list", string.Join(",", counts));
        Check(vm.Bugs.Count == 6 && vm.StatusText == "6 open reports", "everything is shown to begin with", vm.StatusText);

        // Pressing a button filters the loaded rows, without another round trip.
        var ffb = vm.AppTagButtons[0];
        ffb.IsSelected = true;
        Check(vm.Bugs.Count == 3 && vm.Bugs.All(row => row.TagsText.Contains("App / FFB")), "FFB shows its three reports", string.Join(",", vm.Bugs.Select(b => b.Id)));
        Check(vm.SearchText.Length == 0, "the search box is left alone", vm.SearchText);
        Check(vm.StatusText == "3 of 6 open reports — App / FFB", "status says what is filtered", vm.StatusText);
        Check(ffb.IsSelected && vm.AppTagButtons.Skip(1).All(b => !b.IsSelected), "one button at a time", string.Empty);
        Check(string.Join(",", vm.AppTagButtons.Select(b => b.CountText)) == "3,0,2,1", "counts stay over the whole result", string.Empty);

        // Switching to a tag with no open reports empties the list, and says so.
        var stats = vm.AppTagButtons[1];
        stats.IsSelected = true;
        Check(vm.Bugs.Count == 0 && vm.HasNoResults, "FFBStats has nothing open", vm.Bugs.Count + "/" + vm.HasNoResults);
        Check(vm.StatusText == "0 of 6 open reports — App / FFBStats", "empty status text", vm.StatusText);
        Check(!ffb.IsSelected && stats.IsSelected, "the previous button released", ffb.IsSelected + "/" + stats.IsSelected);

        // Pressing the button that is already down goes back to everything.
        stats.IsSelected = false;
        Check(vm.Bugs.Count == 6, "releasing a button shows everything again", vm.Bugs.Count.ToString());
        Check(vm.StatusText == "6 open reports" && vm.AppTagButtons.All(b => !b.IsSelected), "nothing pressed, plain status", vm.StatusText);

        // Uncategorized: reports carrying no App tag at all.
        var uncat = vm.AppTagButtons[3];
        uncat.IsSelected = true;
        Check(vm.Bugs.Count == 1 && vm.Bugs[0].Id == "4440", "uncategorized finds the untagged report", string.Join(",", vm.Bugs.Select(b => b.Id)));
        Check(uncat.IsSelected, "uncategorized stays pressed", uncat.IsSelected.ToString());
        Check(vm.StatusText == "1 of 6 open reports — no app tag", "uncategorized status text", vm.StatusText);

        // Moving between buttons releases the special one.
        vm.AppTagButtons[2].IsSelected = true;
        Check(vm.Bugs.Count == 2 && !uncat.IsSelected, "Website takes over from uncategorized", vm.Bugs.Count.ToString());
        Check(vm.Bugs.All(row => row.TagsText.Contains("App / Website")), "only Website rows remain", string.Join(",", vm.Bugs.Select(b => b.Id)));

        // An open report that the next filter removes is replaced by one that is still on the board,
        // and the pane stays open instead of shutting itself.
        ffb.IsSelected = true;
        vm.Bugs[0].SelectCommand.Execute(null);
        var openedId = vm.SelectedBug!.Id;
        vm.AppTagButtons[2].IsSelected = true;
        Check(vm.IsDetailOpen && vm.SelectedBug is not null && vm.Bugs.Contains(vm.SelectedBug), "an open report that leaves the board is replaced", (vm.SelectedBug?.Id ?? "none") + "/" + vm.IsDetailOpen);
        Check(vm.SelectedBug!.Id != openedId && vm.SelectedBug.IsSelected && !vm.Bugs.Any(row => row.Id == openedId && row.IsSelected), "the ring moves to a card that is on show", vm.SelectedBug.Id);

        // A refresh keeps the pressed button and its rows.
        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.Bugs.Count == 2 && vm.AppTagButtons[2].IsSelected, "a refresh keeps the pressed button", vm.Bugs.Count + "/" + vm.AppTagButtons[2].IsSelected);

        // Typing in the search box presses and releases nothing: they are separate filters.
        vm.SearchText = "App / FFB";
        vm.ApplySearch();
        Check(vm.AppTagButtons[2].IsSelected && !vm.AppTagButtons[0].IsSelected, "typing a tag name presses no button", string.Empty);
        vm.AppTagButtons[2].IsSelected = false;
        vm.SearchText = string.Empty;
        vm.ApplySearch();
        Check(vm.Bugs.Count == 6, "clearing the box shows everything", vm.Bugs.Count.ToString());

        // If the vocabulary can't be fetched, the special button still works and nothing is broken.
        _tagsMode = "error";
        var degraded = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await degraded.StartAsync();
        Check(string.Join(",", degraded.AppTagButtons.Select(b => b.Label)) == "Uncategorized", "failed vocabulary leaves the uncategorized button", string.Join(",", degraded.AppTagButtons.Select(b => b.Label)));
        Check(!degraded.HasError && degraded.Bugs.Count == 6, "a failed tags call costs nothing else", degraded.Bugs.Count + "/" + degraded.ErrorMessage);
        degraded.AppTagButtons[0].IsSelected = true;
        Check(degraded.Bugs.Count == 1 && degraded.Bugs[0].Id == "4440", "and it still filters", degraded.Bugs.Count.ToString());
        _tagsMode = "ok";

        // The button row follows the vocabulary, not the results.
        _searchMode = "none";
        var nothingFound = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await nothingFound.StartAsync();
        Check(nothingFound.AppTagButtons.Count == 4 && nothingFound.AppTagButtons.All(b => b.Count == 0), "empty results leave four buttons at zero", string.Join(",", nothingFound.AppTagButtons.Select(b => b.CountText)));
        Check(nothingFound.StatusText == "0 open reports", "empty results status text", nothingFound.StatusText);
        _searchMode = "ok";
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- the board

    /// <summary>
    /// Columns along the X axis. The same six reports as above: three carry App / FFB, two App /
    /// Website, one carries no App tag, and three carry a Skill tag each of its own.
    /// </summary>
    /// <summary>
    /// Sign-in: the token endpoint call, token reuse and expiry, bearer headers on the bug API,
    /// falling back to anonymous, the account panel's save/check/remove, and Credential Manager.
    /// </summary>
    private static async Task AuthTests(string root)
    {
        Console.WriteLine("== sign-in ==");
        const string tokenUrl = "http://127.0.0.1:18077/api/oauth/token";
        var good = new OAuthClientCredentials(TestClientId, TestClientSecret);

        // Endpoint rules: the secret only goes over https, or to this machine.
        Check(OAuthTokenProvider.IsAcceptableEndpoint(null, out _) && OAuthTokenProvider.NormalizeEndpoint("  ") == "https://fumbbl.com/api/oauth/token", "blank endpoint means FUMBBL's", string.Empty);
        Check(OAuthTokenProvider.IsAcceptableEndpoint("https://example.test/token", out _) && OAuthTokenProvider.IsAcceptableEndpoint(tokenUrl, out _), "https and loopback http are accepted", string.Empty);
        Check(!OAuthTokenProvider.IsAcceptableEndpoint("http://example.test/token", out var plain) && plain!.Contains("https"), "plain http elsewhere is refused", plain ?? "");
        Check(!OAuthTokenProvider.IsAcceptableEndpoint("not a url", out _), "a non-address is refused", string.Empty);
        Check(!good.ToString().Contains(TestClientSecret) && good.ToString().Contains(TestClientId), "credentials print without the secret", good.ToString());

        // Tokens: fetched once, reused, replaced near expiry.
        var now = DateTimeOffset.Parse("2026-12-05T12:00:00Z");
        var provider = new OAuthTokenProvider(good, tokenUrl, clock: () => now);
        var before = _tokensIssued;
        var first = await provider.GetTokenAsync();
        var again = await provider.GetTokenAsync();
        Check(first.StartsWith("tok-") && first == again && _tokensIssued == before + 1, "a token is fetched once and reused", first + "/" + again);
        Check(_lastTokenBody == "grant_type=client_credentials", "the grant goes in the form body", _lastTokenBody);
        now = now.AddMinutes(59.5);
        var renewed = await provider.GetTokenAsync();
        Check(renewed != first, "a token about to expire is replaced", renewed);
        provider.Invalidate();
        Check(await provider.GetTokenAsync() != renewed, "an invalidated token is replaced", string.Empty);

        var refused = new OAuthTokenProvider(good with { ClientSecret = "wrong" }, tokenUrl);
        var refusal = await Catch(() => refused.GetTokenAsync());
        Check(refusal is FumbblApiException && refusal.Message.Contains("Authorization failed") && !refusal.Message.Contains("wrong"), "a refused secret says so, without echoing it", refusal?.Message ?? "no error");
        var insecure = await Catch(() => new OAuthTokenProvider(good, "http://example.test/token").GetTokenAsync());
        Check(insecure is FumbblApiException && insecure.Message.Contains("https"), "an insecure endpoint is never called", insecure?.Message ?? "no error");

        // The bug API: anonymous without Auth, bearer with it, anonymous again when sign-in fails.
        var client = new FumbblBugClient(apiRoot: root);
        await client.GetTagsAsync();
        Check(_lastAuthorization is null, "no account, no Authorization header", _lastAuthorization ?? "");
        client.Auth = new OAuthTokenProvider(good, tokenUrl);
        await client.GetTagsAsync();
        Check(_lastAuthorization is { } signed && signed.StartsWith("Bearer tok-"), "signed in, reads carry the bearer token", _lastAuthorization ?? "none");
        client.Auth = refused;
        var stillRead = await client.SearchAsync(null);
        Check(stillRead.Count > 0 && _lastAuthorization is null, "a failing sign-in doesn't stop reading", stillRead.Count + " " + (_lastAuthorization ?? "anonymous"));

        // A token the API stops accepting is swapped for a fresh one, once.
        client.Auth = new OAuthTokenProvider(good, tokenUrl);
        await client.GetTagsAsync();
        _rejectedToken = _lastAuthorization!["Bearer ".Length..];
        var afterRevoke = await client.SearchAsync(null);
        Check(afterRevoke.Count > 0 && _lastAuthorization != "Bearer " + _rejectedToken && _lastAuthorization!.StartsWith("Bearer tok-"), "a rejected token is replaced and the call retried", _lastAuthorization ?? "");
        _rejectedToken = null;

        var coach = await client.GetSignedInCoachAsync();
        Check(coach.Id == 16154 && coach.DisplayName == "TestCoach", "identity and name of the signed-in coach", coach.ToString());
        var anonymous = await Catch(() => new FumbblBugClient(apiRoot: root).GetSignedInCoachAsync());
        Check(anonymous is FumbblApiException, "no account, no identity", anonymous?.Message ?? "no error");

        // The account panel, through the main view model, on an in-memory store.
        var settings = new UserSettings { TokenEndpoint = tokenUrl };
        var saved = new InMemoryCredentialStore(good);
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), settings, saved);
        Check(vm.Account.ClientId == TestClientId && vm.Account.ClientSecret.Length == 0 && vm.Account.HasSavedSecret, "saved credentials fill the id, never the secret box", vm.Account.ClientSecret);
        await vm.StartAsync();
        Check(vm.Account.IsSignedIn && vm.Account.BadgeText == "TestCoach" && vm.Account.StatusText == "Signed in as TestCoach.", "saved credentials sign in on start", vm.Account.StatusText);
        Check(vm.Bugs.Count > 0 && _lastAuthorization is { } startup && startup.StartsWith("Bearer "), "and the board loads signed in", _lastAuthorization ?? "anonymous");
        Check(vm.CaptureSettings().TokenEndpoint == tokenUrl, "a custom endpoint is remembered", vm.CaptureSettings().TokenEndpoint ?? "null");
        vm.Account.TokenEndpoint = "https://fumbbl.com/api/oauth/token";
        Check(vm.CaptureSettings().TokenEndpoint is null, "the default endpoint is remembered as the default", vm.CaptureSettings().TokenEndpoint ?? "null");
        vm.Account.TokenEndpoint = tokenUrl;

        await vm.Account.SaveCommand.ExecuteAsync(null);
        Check(vm.Account.IsSignedIn && saved.Read() == good, "saving with the secret box empty keeps the saved secret", vm.Account.StatusText);

        vm.Account.ClientSecret = "wrong";
        await vm.Account.SaveCommand.ExecuteAsync(null);
        Check(vm.Account.HasProblem && !vm.Account.IsSignedIn && vm.Account.StatusText.Contains("Authorization failed") && vm.Account.BadgeText.Length == 0, "a wrong secret shows as a problem", vm.Account.StatusText);
        Check(vm.Account.ClientSecret.Length == 0, "the typed secret is cleared once stored", string.Empty);
        await vm.SearchAsync();
        Check(vm.Bugs.Count > 0 && string.IsNullOrEmpty(vm.ErrorMessage), "the board still loads anonymously", vm.ErrorMessage);

        vm.Account.TokenEndpoint = "http://example.test/token";
        vm.Account.ClientSecret = TestClientSecret;
        await vm.Account.SaveCommand.ExecuteAsync(null);
        Check(vm.Account.StatusText.Contains("https") && saved.Read()!.ClientSecret == "wrong", "an insecure endpoint stops the save before anything is stored", vm.Account.StatusText);
        vm.Account.TokenEndpoint = "";
        vm.Account.TokenEndpoint = tokenUrl;
        await vm.Account.SaveCommand.ExecuteAsync(null);
        Check(vm.Account.IsSignedIn && saved.Read() == good, "fixing the secret signs back in", vm.Account.StatusText);

        vm.Account.RemoveCommand.Execute(null);
        Check(saved.Read() is null && vm.Account.State == AccountState.NotConfigured && vm.Account.ClientId.Length == 0 && !vm.Account.RemoveCommand.CanExecute(null), "Remove forgets the credentials", vm.Account.StatusText);
        await vm.SearchAsync();
        Check(_lastAuthorization is null, "and the board goes back to anonymous", _lastAuthorization ?? "");

        var fresh = new MainViewModel(new FumbblBugClient(apiRoot: root));
        Check(fresh.Account.State == AccountState.NotConfigured && !fresh.Account.SaveCommand.CanExecute(null), "no store means not signed in, and nothing to save yet", fresh.Account.StatusText);
        fresh.Account.ClientId = "someone";
        Check(!fresh.Account.SaveCommand.CanExecute(null), "an id without a secret can't be saved", string.Empty);
        fresh.Account.ClientSecret = "x";
        Check(fresh.Account.SaveCommand.CanExecute(null), "an id and a secret can", string.Empty);

        // The real store, on a throwaway entry of its own.
        var windows = new WindowsCredentialStore("BugManager:verify-harness (safe to delete)");
        windows.Delete();
        Check(windows.Read() is null, "Credential Manager: nothing saved reads as null", string.Empty);
        var unicode = new OAuthClientCredentials("client-é", "sêcret with spaces and ünïcode ✓");
        windows.Save(unicode);
        Check(windows.Read() == unicode, "Credential Manager: saved credentials read back exactly", windows.Read()?.ClientId ?? "null");
        windows.Save(good);
        Check(windows.Read() == good, "Credential Manager: saving again replaces", string.Empty);
        windows.Delete();
        windows.Delete();
        Check(windows.Read() is null, "Credential Manager: delete removes it, and a second delete is harmless", string.Empty);
        Console.WriteLine();
    }

    /// <summary>
    /// Changing reports: the two write endpoints as FUMBBL's own page calls them, the status board's
    /// and a tag board's drag and drop, the pane's menus, refusals, and being signed out.
    /// </summary>
    private static async Task EditTests(string root)
    {
        Console.WriteLine("== editing ==");
        const string tokenUrl = "http://127.0.0.1:18077/api/oauth/token";
        var good = new OAuthClientCredentials(TestClientId, TestClientSecret);

        // The client on its own.
        var anonymous = new FumbblBugClient(apiRoot: root);
        var signedOut = await Catch(() => anonymous.SetStatusAsync("4692", "accepted"));
        Check(signedOut is FumbblApiException && signedOut.Message.Contains("Sign in"), "a write needs an account", signedOut?.Message ?? "no error");
        var client = new FumbblBugClient(apiRoot: root) { Auth = new OAuthTokenProvider(good, tokenUrl) };
        var bogus = await Catch(() => client.SetStatusAsync("4692", "fixed"));
        Check(bogus is ArgumentException, "only the tracker's five statuses can be set", bogus?.GetType().Name ?? "no error");
        _writes.Clear();
        await client.SetStatusAsync("4692", " Retest ");
        Check(_writes.Count == 1 && _writes[0].Path == "/api/bug/setstatus/4692/retest" && _writes[0].Authorization!.StartsWith("Bearer tok-"), "setstatus/{id}/{status}, signed", string.Join(";", _writes.Select(w => w.Path)));
        _writes.Clear();
        await client.UpdateTagsAsync("4692", new[] { "162", "163" }, new[] { "161" });
        Check(_writes.Single().Path == "/api/bug/postcomment/4692" && _writes[0].Body == "comment=&addTags=162%2C163&removeTags=161&images=", "postcomment with tag ids, comma-separated, and no title", _writes[0].Body);
        _writes.Clear();
        await client.UpdateTagsAsync("4692", Array.Empty<string>(), Array.Empty<string>());
        Check(_writes.Count == 0, "no change sends nothing", string.Empty);
        _writeMode = "error";
        var refusal = await Catch(() => client.SetStatusAsync("4692", "closed"));
        Check(refusal is FumbblApiException && refusal.Message.Contains("You may not change this report"), "the API's refusal comes through", refusal?.Message ?? "no error");
        _writeMode = "ok";

        // The status board.
        var store = new InMemoryCredentialStore(good);
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { TokenEndpoint = tokenUrl }, store);
        await vm.StartAsync();
        Check(vm.CanEdit && vm.GroupCategory == MainViewModel.StatusAxis, "signed in, edits are on", string.Empty);
        var card = vm.Bugs.Single(b => b.Id == "4633");
        var accepted = vm.BoardGroups.Single(g => g.Key == "accepted");
        var closed = vm.BoardGroups.Single(g => g.Key == "closed");
        Check(vm.DescribeMove(card, accepted, accepted) is null && vm.DescribeMove(card, accepted, closed) == "Move to Closed", "a drop says what it will do, and a drop where it started does nothing", vm.DescribeMove(card, accepted, closed) ?? "null");
        _writes.Clear();
        await vm.MoveCardAsync(card, accepted, closed);
        Check(_writes.Single().Path == "/api/bug/setstatus/4633/closed", "dropping on a status column sets that status", string.Join(";", _writes.Select(w => w.Path)));
        Check(card.Bug.Status == "closed" && card.StatusLabel == "Closed" && Columns(vm) == "New:0,Needs info:2,Accepted:2,Retest:0,Closed:2", "the card moves once FUMBBL agrees", Columns(vm));
        var emptyRetest = vm.BoardGroups.Single(g => g.Key == "retest");
        Check(emptyRetest.Count == 0 && vm.DescribeMove(card, vm.BoardGroups.Single(g => g.Key == "closed"), emptyRetest) == "Move to Retest", "an empty column is there to drop on", vm.DescribeMove(card, vm.BoardGroups.Single(g => g.Key == "closed"), emptyRetest) ?? "null");
        Check(string.IsNullOrEmpty(vm.ErrorMessage) && !vm.IsSaving, "and nothing is left pending", vm.ErrorMessage);

        // The pane's menus.
        card.SelectCommand.Execute(null);
        await WaitUntil(() => vm.HasDetail && !vm.IsDetailBusy, "the pane opens");
        Check(string.Join("|", vm.DetailFields) == "Status: Closed|App: Website|Severity: None", "the pane lists status, App, and the categories in the picker", string.Join("|", vm.DetailFields));
        var statusField = vm.DetailFields[0];
        Check(statusField.IsStatus && string.Join(",", statusField.Options.Select(o => o.Key)) == "new,needinfo,accepted,retest,closed" && statusField.Options.Single(o => o.IsCurrent).Key == "closed" && !statusField.CanRemove,
            "status offers the five, ticks the current one, and can't be removed", string.Join(",", statusField.Options.Select(o => o.Label)));
        var appField = vm.DetailFields[1];
        Check(string.Join(",", appField.Options.Select(o => o.Label)) == "FFB,FFBStats,Website" && appField.CanRemove && appField.CanEdit, "a category offers its tags and a Remove", string.Join(",", appField.Options.Select(o => o.Label)));

        _writes.Clear();
        await vm.SetCategoryTagAsync(card, "App", "App / FFB");
        Check(_writes.Single().Path == "/api/bug/postcomment/4633" && _writes[0].Body == "comment=&addTags=162&removeTags=161&images=", "picking another value swaps the tag", _writes[0].Body);
        Check(Format.Tags(card.Bug.Tags) == "App / FFB" && vm.DetailFields[1].ValueText == "FFB", "and the pane shows it", vm.DetailFields[1].ValueText);
        _writes.Clear();
        await vm.SetCategoryTagAsync(card, "App", "App / FFB");
        Check(_writes.Count == 0, "picking the current value sends nothing", string.Empty);
        await vm.SetStatusAsync(card, "closed");
        Check(_writes.Count == 0, "nor does picking the current status", string.Empty);
        await vm.SetCategoryTagAsync(card, "App", null);
        Check(_writes.Single().Body == "comment=&addTags=&removeTags=162&images=" && (card.Bug.Tags?.Count ?? 0) == 0 && vm.DetailFields[1].ValueText == "None", "Remove takes the tag off", _writes.Single().Body);
        await vm.SetStatusAsync(card, "needinfo");
        Check(card.Bug.Status == "needinfo" && vm.DetailFields[0].ValueText == "Needs info", "the status menu sets the status", vm.DetailFields[0].ValueText);
        _writes.Clear();
        await vm.SetCategoryTagAsync(card, "App", "App / Nowhere");
        Check(_writes.Count == 0 && vm.ErrorMessage.Contains("isn't known"), "a tag with no known id isn't guessed at", vm.ErrorMessage);
        vm.ErrorMessage = string.Empty;

        // A tag board: a card leaves the column it came from and joins the one it lands on.
        vm.GroupCategory = "App";
        var rot = vm.Bugs.Single(b => b.Id == "4490");
        var website = vm.BoardGroups.Single(g => g.Key == "App / Website");
        var ffb = vm.BoardGroups.Single(g => g.Key == "App / FFB");
        Check(vm.DescribeMove(rot, website, ffb) == "Move to FFB", "a tag move is described", vm.DescribeMove(rot, website, ffb) ?? "null");
        _writes.Clear();
        await vm.MoveCardAsync(rot, website, ffb);
        Check(_writes.Single().Body == "comment=&addTags=162&removeTags=161&images=", "the old column's tag goes, the new one's comes", _writes.Single().Body);
        Check(Format.Tags(rot.Bug.Tags) == "Skill / Nurgle's Rot  ·  App / FFB", "tags in other categories stay", Format.Tags(rot.Bug.Tags));

        var ungrouped = vm.BoardGroups.Single(g => g.IsUngrouped);
        var lone = ungrouped.Bugs.First();
        ffb = vm.BoardGroups.Single(g => g.Key == "App / FFB");
        Check(vm.DescribeMove(lone, ungrouped, ffb) == "Add FFB", "from Ungrouped is an add", vm.DescribeMove(lone, ungrouped, ffb) ?? "null");
        _writes.Clear();
        await vm.MoveCardAsync(lone, ungrouped, ffb);
        Check(_writes.Single().Body == "comment=&addTags=162&removeTags=&images=", "and only adds", _writes.Single().Body);

        var ffbCard = vm.Bugs.Single(b => b.Id == "4692");
        ffb = vm.BoardGroups.Single(g => g.Key == "App / FFB");
        ungrouped = vm.BoardGroups.Single(g => g.IsUngrouped);
        Check(vm.DescribeMove(ffbCard, ffb, ungrouped) == "Remove FFB" && vm.DescribeMove(ffbCard, ffb, ffb) is null, "to Ungrouped is a removal", vm.DescribeMove(ffbCard, ffb, ungrouped) ?? "null");
        _writes.Clear();
        await vm.MoveCardAsync(ffbCard, ffb, ungrouped);
        Check(_writes.Single().Body == "comment=&addTags=&removeTags=162&images=" && (ffbCard.Bug.Tags?.Count ?? 0) == 0, "which takes the tag off", _writes.Single().Body);
        Check(vm.DescribeMove(vm.Bugs.Single(b => b.Id == "4738"), vm.BoardGroups.Single(g => g.Key == "App / FFB"), vm.BoardGroups.Single(g => g.IsUngrouped)) == "Remove FFB", "the caption names the column's tag", string.Empty);

        // Refused: nothing changes, and the error line says why.
        _writeMode = "error";
        var steady = vm.Bugs.Single(b => b.Id == "4440");
        var before = steady.Bug;
        await vm.SetStatusAsync(steady, "retest");
        Check(ReferenceEquals(steady.Bug, before) && vm.ErrorMessage.Contains("#4440") && vm.ErrorMessage.Contains("You may not change this report") && !vm.IsSaving, "a refused change leaves the card as it was", vm.ErrorMessage);
        _writeMode = "ok";

        // Signed out: values still show, but nothing can be changed or dragged.
        vm.Account.RemoveCommand.Execute(null);
        steady.SelectCommand.Execute(null);
        await WaitUntil(() => vm.HasDetail && !vm.IsDetailBusy, "the pane opens signed out");
        Check(!vm.CanEdit && vm.DetailFields.Count > 0 && vm.DetailFields.All(f => !f.CanEdit) && vm.DetailFields[0].ToolTip.Contains("Sign in"), "signed out, the pane's values don't open", vm.DetailFields[0].ToolTip);
        Check(vm.DescribeMove(steady, vm.BoardGroups.Single(g => g.IsUngrouped), vm.BoardGroups.First(g => !g.IsUngrouped)) is null, "and cards can't be dropped", string.Empty);
        _writes.Clear();
        await vm.SetStatusAsync(steady, "retest");
        Check(_writes.Count == 0 && vm.ErrorMessage.Contains("Sign in"), "a change asked for anyway says to sign in", vm.ErrorMessage);
        Console.WriteLine();
    }

    /// <summary>Reordering columns: per grouping, kept through rebuilds, remembered between runs, and reset.</summary>
    private static async Task SearchTests(string root)
    {
        Console.WriteLine("== Search box ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await vm.StartAsync();
        await vm.PosterReading; // so the text checks below aren't told the threads are still being read

        string Find(string query)
        {
            vm.SearchText = query;
            vm.ApplySearch();
            return string.Join(",", vm.Bugs.Select(b => b.Id));
        }

        Check(Find("trickster") == "4738", "a word in the title", Find("trickster"));
        Check(Find("TRICK") == "4738", "the start of a word, any case", Find("TRICK"));
        Check(Find("trikster") == "4738", "one typo", Find("trikster"));
        Check(Find("tirckster") == "4738", "two letters swapped", Find("tirckster"));
        Check(Find("hypnotc gaze") == "4738", "every word, typos and all", Find("hypnotc gaze"));
        Check(Find("trickster hypnotic") == "4738", "in any order", Find("trickster hypnotic"));
        Check(Find("trkstr") == "4738", "letters in order with a few skipped", Find("trkstr"));
        Check(Find("skink") == "4692", "a word only in the text", Find("skink"));
        Check(Find("caledor") == "4440", "a word stuck to an emoji", Find("caledor"));
        Check(Find("takeroot") == "4739", "across a word break", Find("takeroot"));
        Check(Find("dont") == "4490", "an apostrophe doesn't split a word", Find("dont"));
        Check(Find("rêvived") == "4490", "accents don't matter", Find("rêvived"));
        Check(Find("ma9") == "4633", "short words with digits", Find("ma9"));
        Check(Find("4738") == "4738", "a report's number", Find("4738"));
        Check(Find("skill") == "4490", "typo tolerance stops short of a different word (skill is not skink)", Find("skill"));
        Check(Find("ski") == "4692,4490", "a short word only matches word starts (equal matches keep the server's order)", Find("ski"));
        Check(Find("trickster zebra").Length == 0 && vm.HasNoResults, "one word matching nowhere is no match", Find("trickster zebra"));
        Check(Find("xyzzy").Length == 0 && vm.StatusText == "0 of 6 open reports", "nothing found says so", vm.StatusText);

        // Best first: a title match outranks a mention in the text.
        var game = Find("game");
        Check(game == "4490,4440,4692", "title matches come first (4490 and 4440 have it in the title, 4692 in the text)", game);
        Check(vm.StatusText == "3 of 6 open reports" && vm.ActiveFilters.Single().Label == "Search: game", "status and pill", vm.StatusText);

        // The cards in a column follow the same order.
        vm.GroupCategory = MainViewModel.StatusAxis;
        var accepted = vm.BoardGroups.Single(g => g.Key == "accepted");
        Check(accepted.Bugs.Select(b => b.Id).FirstOrDefault() == "4440", "a column lists the best match first", string.Join(",", accepted.Bugs.Select(b => b.Id)));

        // With an app button: both hold, and the counts say what each button would leave.
        Check(string.Join(",", vm.AppTagButtons.Select(b => b.CountText)) == "1,0,1,1", "button counts follow the search", string.Join(",", vm.AppTagButtons.Select(b => b.CountText)));
        vm.AppTagButtons[0].IsSelected = true;
        Check(string.Join(",", vm.Bugs.Select(b => b.Id)) == "4692" && vm.SearchText == "game", "search and button together", string.Join(",", vm.Bugs.Select(b => b.Id)));
        vm.AppTagButtons[0].IsSelected = false;
        Check(vm.Bugs.Count == 3 && vm.SearchText == "game", "releasing the button keeps the search", vm.Bugs.Count.ToString());

        // A refresh keeps the search.
        await vm.SearchAsync();
        Check(string.Join(",", vm.Bugs.Select(b => b.Id)) == "4490,4440,4692", "a refresh keeps the search and its order", string.Join(",", vm.Bugs.Select(b => b.Id)));

        // Blank or punctuation only: everything, in the server's order.
        Check(Find("  - ") == "4692,4490,4738,4633,4739,4440" && !vm.HasActiveFilters, "nothing searchable means no search", Find("  - "));

        // Posters: every thread on the list is read in the background, and a name finds the reports
        // its owner wrote in. Only 4692 and 4490 have threads here; the rest fail and are skipped.
        Find(string.Empty);
        await vm.PosterReading;
        Check(!vm.IsReadingPosters, "the threads have been read", string.Empty);
        Check(string.Join(",", vm.PostersOf("4692")) == "iena,BaronBucky,natsirtdm", "each poster once, in thread order", string.Join(",", vm.PostersOf("4692")));
        Check(Find("baronbucky") == "4692", "a poster's name finds the report", Find("baronbucky"));
        Check(Find("baron") == "4692" && Find("natsirdtm") == "4692", "by the start of the name, or with a typo", Find("natsirdtm"));
        Check(Find("slowauthor") == "4490", "a slow thread is waited for", Find("slowauthor"));
        Check(Find("rijssiej").Length == 0, "changing tags alone doesn't make someone a poster", Find("rijssiej"));
        Check(Find("iena skink") == "4692" && Find("iena trickster").Length == 0, "a name and a word together", Find("iena skink"));

        // A refresh re-reads only threads with a post since; here none (the two failed ones are retried).
        var before = _commentReads;
        await vm.SearchAsync();
        await vm.PosterReading;
        Check(_commentReads - before == 2, "a refresh doesn't re-read threads it already has", (_commentReads - before).ToString());
        Check(Find("baronbucky") == "4692", "and still knows who posted", Find("baronbucky"));

        // A search made while threads are still being read finds the rest when they arrive.
        var fresh = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await fresh.SearchAsync();
        fresh.SearchText = "slowauthor";
        fresh.ApplySearch();
        Check(fresh.IsReadingPosters && fresh.Bugs.Count == 0 && fresh.StatusText.Contains("still reading", StringComparison.Ordinal), "a name search says the threads are still being read", fresh.StatusText);
        await fresh.PosterReading;
        Check(string.Join(",", fresh.Bugs.Select(b => b.Id)) == "4490" && fresh.StatusText == "1 of 6 open reports", "and the board catches up when they are", fresh.StatusText);

        // The matcher on its own.
        var bug = new BugSummary { Id = "1", Title = "Re-roll button does nothing", Text = "[b]Second[/b] roll on the [url=https://x]sheet[/url]" };
        Check(FuzzySearch.Matches(bug, "reroll") && FuzzySearch.Matches(bug, "second sheet") && FuzzySearch.Matches(bug, "nothign"), "markup is searched as plain text", string.Empty);
        Check(FuzzySearch.Matches(bug, "") && FuzzySearch.Score(bug, FuzzySearch.Terms(null)) == 0, "an empty search matches everything", string.Empty);
        Check(!FuzzySearch.Matches(bug, "rol button xyz"), "every word must match", string.Empty);
        Check(FuzzySearch.Matches(bug, "sheet kalimar", new[] { "Kalimar" }) && !FuzzySearch.Matches(bug, "kalimar"), "names count only when given", string.Empty);

        // Letters may be skipped, but only a few at a time: a long text can't spell a word out of
        // letters spread over its sentences.
        var spread = new BugSummary { Id = "2", Title = "Report", Text = "a long walk to the zoo by the old harbour, quietly reading every sign" };
        Check(FuzzySearch.MaxGap == 2, "the gap limit is two characters", FuzzySearch.MaxGap.ToString());
        Check(FuzzySearch.Matches(spread, "hrbr"), "two skipped at a time match (h_r_b_r)", string.Empty);
        Check(!FuzzySearch.Matches(spread, "hor"), "three skipped don't (h-arb-o)", string.Empty);
        Check(!FuzzySearch.Matches(spread, "lwzoo") && !FuzzySearch.Matches(spread, "alzbh"), "letters far apart don't match", string.Empty);
        Check(FuzzySearch.Matches(spread, "arbour") && !FuzzySearch.Matches(spread, "rbr"), "skipping starts at a word start (a plain run inside a word is fine)", string.Empty);
        Check(FuzzySearch.Matches(spread, "longwalk") && !FuzzySearch.Matches(spread, "lngwlk"), "skipping stays inside a word (run-together words still match in full)", string.Empty);

        // Long text stays quick: a few thousand words, searched a hundred times.
        var words = string.Join(" ", Enumerable.Range(0, 4000).Select(i => "word" + (i % 97) + " filler"));
        var big = new BugSummary { Id = "3", Title = "Big", Text = words };
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
        {
            FuzzySearch.Matches(big, "qwxz" + i);
        }

        Check(timer.ElapsedMilliseconds < 2000, "a long report is searched quickly", timer.ElapsedMilliseconds + " ms");
        Console.WriteLine();
    }

    private static async Task ColumnOrderTests(string root)
    {
        Console.WriteLine("== column order ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        await vm.StartAsync();
        Check(Columns(vm) == "New:0,Needs info:2,Accepted:3,Retest:0,Closed:1" && !vm.HasCustomColumnOrder, "the usual order to start with", Columns(vm));

        var closed = vm.BoardGroups.Single(g => g.Key == "closed");
        var closedPanel = closed.Bugs.ToList();
        vm.MoveColumn(closed, 0);
        Check(Columns(vm) == "Closed:1,New:0,Needs info:2,Accepted:3,Retest:0" && vm.HasCustomColumnOrder, "a column moves to where it's put", Columns(vm));
        Check(ReferenceEquals(vm.BoardGroups[0], closed) && closed.Bugs.SequenceEqual(closedPanel), "moved in place, cards and all", string.Empty);
        vm.MoveColumnTo(vm.BoardGroups.Single(g => g.Key == "retest"), vm.BoardGroups.Single(g => g.Key == "new"));
        Check(Columns(vm) == "Closed:1,Retest:0,New:0,Needs info:2,Accepted:3", "dropped on a column, it takes that column's place", Columns(vm));
        vm.MoveColumn(vm.BoardGroups[0], 99);
        Check(Columns(vm) == "Retest:0,New:0,Needs info:2,Accepted:3,Closed:1", "a step past the end stops at the end", Columns(vm));
        vm.MoveColumn(vm.BoardGroups[^1], -5);
        Check(Columns(vm) == "Closed:1,Retest:0,New:0,Needs info:2,Accepted:3", "and before the start at the start", Columns(vm));

        // Each grouping has its own order.
        vm.GroupCategory = "App";
        Check(Columns(vm) == "FFB:3,FFBStats:0,Website:2,Ungrouped:1", "another grouping keeps its usual order", Columns(vm));
        vm.MoveColumnTo(vm.BoardGroups.Single(g => g.IsUngrouped), vm.BoardGroups[0]);
        vm.MoveColumnTo(vm.BoardGroups.Single(g => g.Title == "Website"), vm.BoardGroups.Single(g => g.Title == "FFB"));
        Check(Columns(vm) == "Ungrouped:1,Website:2,FFB:3,FFBStats:0", "Ungrouped can move too", Columns(vm));
        vm.GroupCategory = MainViewModel.StatusAxis;
        Check(Columns(vm) == "Closed:1,Retest:0,New:0,Needs info:2,Accepted:3", "and switching back finds Status as it was left", Columns(vm));

        // Rebuilds — a filter, a reload — keep the order.
        vm.AppTagButtons[0].IsSelected = true;
        Check(vm.BoardGroups[0].Key == "closed" && vm.BoardGroups[1].Key == "retest", "a filter keeps the order", Columns(vm));
        vm.AppTagButtons[0].IsSelected = false;
        await vm.SearchAsync();
        Check(Columns(vm) == "Closed:1,Retest:0,New:0,Needs info:2,Accepted:3", "so does reloading", Columns(vm));

        // Remembered between runs.
        var captured = vm.CaptureSettings();
        Check(captured.ColumnOrder is { Count: 2 } orders
              && string.Join(",", orders["Status"]) == "closed,retest,new,needinfo,accepted"
              && string.Join(",", orders["App"]) == UserSettings.UngroupedColumnKey + ",App / Website,App / FFB,App / FFBStats",
            "each grouping's order is captured", string.Join(" | ", captured.ColumnOrder?.Select(p => p.Key + ": " + string.Join(",", p.Value)) ?? Array.Empty<string>()));
        var path = Path.Combine(Path.GetTempPath(), "bugmanager-verify-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new SettingsStore(path);
            Check(store.Save(captured), "the order saves to the settings file", path);
            var loaded = store.Load();
            var again = new MainViewModel(new FumbblBugClient(apiRoot: root), loaded);
            await again.StartAsync();
            Check(Columns(again) == "Closed:1,Retest:0,New:0,Needs info:2,Accepted:3", "and is there next run", Columns(again));
            again.GroupCategory = "App";
            Check(Columns(again) == "Ungrouped:1,Website:2,FFB:3,FFBStats:0", "for every grouping", Columns(again));
            Check(File.ReadAllText(path).Contains("\"columnOrder\""), "under columnOrder in the file", string.Empty);
        }
        finally
        {
            File.Delete(path);
        }

        // A partial or stale order: listed columns first, the rest in their usual order after.
        var partial = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory with
        {
            ColumnOrder = new Dictionary<string, IReadOnlyList<string>> { ["status"] = new[] { "Retest", "gone", "accepted" } },
        });
        await partial.StartAsync();
        Check(Columns(partial) == "Retest:0,Accepted:3,New:0,Needs info:2,Closed:1", "unlisted columns follow in their usual order; unknown keys are skipped", Columns(partial));
        partial.MoveColumn(partial.BoardGroups.Single(g => g.Key == "closed"), 1);
        Check(string.Join(",", partial.CaptureSettings().ColumnOrder!["status"]) == "retest,gone,closed,accepted,new,needinfo", "a key with no column stays next to the one it followed, for when it is back", string.Join(",", partial.CaptureSettings().ColumnOrder!["status"]));

        // Reset.
        vm.ResetColumnOrder();
        Check(Columns(vm) == "New:0,Needs info:2,Accepted:3,Retest:0,Closed:1" && !vm.HasCustomColumnOrder, "reset puts the grouping back in its usual order", Columns(vm));
        Check(vm.CaptureSettings().ColumnOrder is { Count: 1 } left && left.ContainsKey("App"), "and forgets only that grouping's order", string.Join(",", vm.CaptureSettings().ColumnOrder?.Keys ?? Array.Empty<string>()));
        Check(new MainViewModel().CaptureSettings().ColumnOrder is null, "nothing reordered, nothing saved", string.Empty);
        Console.WriteLine();
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>Settings with no category hidden, for checks that walk every axis.</summary>
    private static readonly UserSettings ShowEveryCategory = new() { HiddenCategories = Array.Empty<string>() };

    /// <summary>The settings panel's Group by list: which categories the picker offers.</summary>
    private static async Task HiddenCategoryTests(string root)
    {
        Console.WriteLine("== hidden categories ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await vm.StartAsync();
        Check(string.Join(",", vm.GroupCategories) == "Severity,Status", "by default the fine-grained categories are left out", string.Join(",", vm.GroupCategories));
        Check(string.Join(",", vm.CategoryToggles) == "Action (hidden),Fixed In (hidden),Kickoff (hidden),Other (hidden),Severity,Skill (hidden),Version (hidden)",
            "the panel lists every category but App and Status", string.Join(",", vm.CategoryToggles));
        Check(vm.HasCategoryToggles, "and says it has some", string.Empty);

        vm.CategoryToggles.Single(t => t.Name == "Skill").IsShown = true;
        Check(string.Join(",", vm.GroupCategories) == "Severity,Skill,Status", "ticking a category puts it back in the picker, in order", string.Join(",", vm.GroupCategories));
        vm.GroupCategory = "Skill";
        vm.CategoryToggles.Single(t => t.Name == "Skill").IsShown = false;
        Check(vm.GroupCategory == MainViewModel.StatusAxis && !vm.GroupCategories.Contains("Skill") && Filled(vm) == "Needs info:2,Accepted:3,Closed:1",
            "hiding the axis in use moves the board to Status", vm.GroupCategory + " " + Columns(vm));

        vm.SetCategoryHidden("severity", true);
        Check(!vm.GroupCategories.Contains("Severity") && !vm.CategoryToggles.Single(t => t.Name == "Severity").IsShown, "hiding from code unticks the box too, whatever the case", string.Join(",", vm.GroupCategories));
        vm.SetCategoryHidden(MainViewModel.StatusAxis, true);
        vm.SetCategoryHidden("App", false);
        Check(string.Join(",", vm.GroupCategories) == "Status" && !vm.GroupCategories.Contains("App"), "Status can't be hidden and App can't be brought back", string.Join(",", vm.GroupCategories));
        Check(string.Join(",", vm.CaptureSettings().HiddenCategories!) == "Action,Fixed In,Kickoff,Other,Severity,Skill,Version", "the hidden set is captured", string.Join(",", vm.CaptureSettings().HiddenCategories!));

        var none = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        await none.StartAsync();
        Check(none.GroupCategories.Count == 8 && none.CategoryToggles.All(t => t.IsShown), "an empty remembered list hides nothing", string.Join(",", none.GroupCategories));
        Check(none.CaptureSettings().HiddenCategories is { Count: 0 }, "and is captured as empty, not as the default", string.Empty);

        var hiddenAxis = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { GroupBy = "Skill" });
        await hiddenAxis.StartAsync();
        Check(hiddenAxis.GroupCategory == MainViewModel.StatusAxis, "a remembered axis that is now hidden falls back to Status", hiddenAxis.GroupCategory ?? "null");

        var own = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { HiddenCategories = new[] { " Severity ", "" } });
        await own.StartAsync();
        Check(string.Join(",", own.GroupCategories) == "Action,Fixed In,Kickoff,Other,Skill,Status,Version", "a remembered list replaces the default", string.Join(",", own.GroupCategories));
        Console.WriteLine();
    }

    private static async Task BoardTests(string root)
    {
        Console.WriteLine("== board columns ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        await vm.StartAsync();

        Check(string.Join(",", vm.GroupCategories) == "Action,Fixed In,Kickoff,Other,Severity,Skill,Status,Version",
            "the axis picker holds every category in the vocabulary but App", string.Join(",", vm.GroupCategories));
        Check(vm.GroupCategory == MainViewModel.StatusAxis && Columns(vm) == "New:0,Needs info:2,Accepted:3,Retest:0,Closed:1", "and opens on Status, every settable status a column", vm.GroupCategory + " " + Columns(vm));

        // App has left the picker (its buttons cover it), but a tag axis is a tag axis: the column
        // rules below are checked on App because these fixtures exercise it best.
        vm.GroupCategory = "App";
        Check(MainViewModel.CategoryOf("Fixed In / Version 1.3.4") == "Fixed In" && MainViewModel.CategoryOf("Blitz") == "Blitz",
            "a tag's category is the part before the separator", MainViewModel.CategoryOf("Blitz"));

        Check(Columns(vm) == "FFB:3,FFBStats:0,Website:2,Ungrouped:1", "one column per tag, ungrouped last", Columns(vm));
        Check(vm.BoardGroups.Single(g => g.Title == "FFBStats").Count == 0, "a tag with nothing open still gets a column to drop on", Columns(vm));
        Check(string.Join(",", vm.BoardGroups[0].Bugs.Select(b => b.Id)) == "4692,4738,4739", "a column keeps the search's order", string.Join(",", vm.BoardGroups[0].Bugs.Select(b => b.Id)));
        Check(vm.BoardGroups[^1].IsUngrouped && vm.BoardGroups[^1].Key is null, "the last column has no tag of its own", vm.BoardGroups[^1].Title);
        Check(vm.BoardGroups.Sum(g => g.Count) == vm.Bugs.Count, "here every card sits in exactly one column", vm.BoardGroups.Sum(g => g.Count) + "/" + vm.Bugs.Count);
        Check(ReferenceEquals(vm.BoardGroups[0].Bugs[0], vm.Bugs[0]), "columns hold the cards themselves, not copies", string.Empty);

        // Clicking a card inside a column is the same click as anywhere else on the board.
        vm.BoardGroups.Single(g => g.Title == "Website").Bugs[0].SelectCommand.Execute(null);
        Check(vm.IsDetailOpen && vm.SelectedBug?.Id == "4490", "a card in a column opens the pane", vm.IsDetailOpen + "/" + (vm.SelectedBug?.Id ?? "none"));
        Check(vm.Bugs[1].IsSelected, "and the ring sits on the card the column holds", string.Empty);

        // Shutting the pane leaves the board alone: same rows, same columns, same axis.
        vm.CloseDetailCommand.Execute(null);
        await Task.Delay(600); // long enough for the slow comments reply for 4490 to arrive
        Check(!vm.IsDetailOpen && vm.SelectedBug is null && vm.Bugs.All(row => !row.IsSelected),
            "a late reply does not bring the pane back", vm.IsDetailOpen + "/" + (vm.SelectedBug?.Id ?? "none"));
        Check(vm.BoardGroups.Count == 4 && vm.GroupCategory == "App", "closing leaves the board standing", Columns(vm));

        // A different axis means different columns, from rows that never moved.
        vm.GroupCategory = "Skill";
        Check(Filled(vm) == "Hypnotic Gaze:1,Nurgle's Rot:1,Take Root:1,Ungrouped:3", "switching the axis rebuilds the columns", Filled(vm));
        Check(vm.BoardGroups.Count > 70 && vm.BoardGroups.Count(g => g.IsUngrouped) == 1, "every skill gets a column", vm.BoardGroups.Count.ToString());
        Check(vm.Bugs.Count == 6 && !vm.IsDetailOpen, "the rows themselves are untouched", vm.Bugs.Count + "/" + vm.IsDetailOpen);
        Check(vm.BoardGroups[0].Title == "Accurate", "a column is named for its tag, without the category in front, in vocabulary order", vm.BoardGroups[0].Title);

        // Filtering rebuilds the columns too, since a column is only worth showing with something in it.
        vm.AppTagButtons[0].IsSelected = true;
        Check(Filled(vm) == "Hypnotic Gaze:1,Take Root:1,Ungrouped:1", "a filter thins the columns out", Filled(vm));
        Check(vm.BoardGroups[^1].Bugs.Single().Id == "4692", "an FFB report with no skill tag is ungrouped here", string.Empty);
        vm.AppTagButtons[0].IsSelected = false;
        Check(Filled(vm) == "Hypnotic Gaze:1,Nurgle's Rot:1,Take Root:1,Ungrouped:3", "releasing the filter puts them back", Filled(vm));

        // Two tags from the axis in one report: both columns are true of it, so it appears in both.
        _searchMode = "pair";
        var pair = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await pair.StartAsync();
        pair.GroupCategory = "App";
        Check(Filled(pair) == "Ungrouped:2", "neither report is an App report", Filled(pair));
        pair.GroupCategory = "Skill";
        Check(Filled(pair) == "Accurate:1,Dodge:1,Ungrouped:1", "two tags in the category, two columns", Filled(pair));
        Check(ReferenceEquals(pair.BoardGroups.Single(g => g.Title == "Accurate").Bugs[0], pair.BoardGroups.Single(g => g.Title == "Dodge").Bugs[0]), "the same card opens from either column", string.Empty);
        Check(pair.BoardGroups.Sum(g => g.Count) == pair.Bugs.Count + 1, "so the columns hold one card more than there are reports", pair.BoardGroups.Sum(g => g.Count) + "/" + pair.Bugs.Count);
        _searchMode = "ok";

        // The other answer the box gives: one column per status instead of one per tag. These six
        // reports are cut for it — a status spelled with a capital, one the app has never seen, one
        // the tracker left blank, one with no tags at all, and one carrying two App tags so the two
        // axes can be compared on the same report.
        _searchMode = "status";
        var byStatus = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await byStatus.StartAsync();
        Check(byStatus.GroupCategory == MainViewModel.StatusAxis, "these reports do not change which axis the board opens on", byStatus.GroupCategory ?? "none");
        byStatus.GroupCategory = "App";

        // The same rows on the tag axis first, so the difference between the axes is measured here
        // rather than asserted: one report in two columns, and totals that overshoot.
        Check(Columns(byStatus) == "FFB:2,FFBStats:1,Website:3,Ungrouped:1", "on the tag axis the two-tag report is in both its columns", Columns(byStatus));
        Check(byStatus.BoardGroups.Sum(g => g.Count) == byStatus.Bugs.Count + 1, "so its column totals run one card over", byStatus.BoardGroups.Sum(g => g.Count) + "/" + byStatus.Bugs.Count);

        byStatus.GroupCategory = MainViewModel.StatusAxis;
        Check(Columns(byStatus) == "New:1,Needs info:0,Accepted:0,Retest:2,Closed:1,Duplicated:1,unknown:1",
            "on the status axis one column per status, in the order a report walks through them", Columns(byStatus));
        Check(byStatus.BoardGroups.Sum(g => g.Count) == byStatus.Bugs.Count,
            "so the status columns total exactly the number of reports", byStatus.BoardGroups.Sum(g => g.Count) + "/" + byStatus.Bugs.Count);
        Check(byStatus.BoardGroups.All(g => !g.IsUngrouped),
            "and nothing is ungrouped, tagged or not", string.Join(",", byStatus.BoardGroups.Select(g => g.Title + ":" + g.IsUngrouped)));

        var retest = byStatus.BoardGroups.Single(g => g.Key == "retest");
        Check(string.Join(",", retest.Bugs.Select(b => b.Id)) == "4802,4803",
            "a status spelled Retest is the same column as retest", string.Join(",", retest.Bugs.Select(b => b.Id)));
        Check(byStatus.BoardGroups.Count(g => g.Bugs.Any(b => b.Id == "4801")) == 1,
            "the report with two app tags has one status column", byStatus.BoardGroups.Count(g => g.Bugs.Any(b => b.Id == "4801")).ToString());
        Check(byStatus.BoardGroups[^2].Key == "duplicated",
            "a status the app has never seen gets its own column after the known ones", byStatus.BoardGroups[^2].Title);
        Check(byStatus.BoardGroups[^1].Title == "unknown" && byStatus.BoardGroups[^1].Bugs.Single().Id == "4806",
            "and a blank status last of all, the way Ungrouped sits last on the tag axis", byStatus.BoardGroups[^1].Title);
        Check(byStatus.BoardGroups[0].Title == "New" && byStatus.BoardGroups[0].ToolTip is null,
            "a status heading is spelled as the cards spell it, with nothing left to explain", byStatus.BoardGroups[0].Title + "/" + (byStatus.BoardGroups[0].ToolTip ?? "no tooltip"));
        Check(ReferenceEquals(byStatus.BoardGroups[0].Bugs[0], byStatus.Bugs[0]),
            "the status columns hold the cards themselves, not copies", string.Empty);

        byStatus.AppTagButtons[0].IsSelected = true;
        Check(Filled(byStatus) == "New:1,Closed:1", "a filter trims the status columns too", Filled(byStatus));
        byStatus.AppTagButtons[0].IsSelected = false;
        Check(Filled(byStatus) == "New:1,Retest:2,Closed:1,Duplicated:1,unknown:1", "releasing the filter puts them back", Filled(byStatus));

        // A card inside a status column is a card anywhere else on the board.
        byStatus.BoardGroups[0].Bugs[0].SelectCommand.Execute(null);
        Check(byStatus.IsDetailOpen && byStatus.SelectedBug?.Id == "4801", "a card in a status column opens the pane", byStatus.IsDetailOpen + "/" + (byStatus.SelectedBug?.Id ?? "none"));
        byStatus.CloseDetailCommand.Execute(null);

        // Status is the one axis that exists before either startup reply does, so it is the one that
        // can be chosen while both are still in flight — and the preference for App must not come
        // back over it when they land.
        _searchMode = "slow";
        var chosenStatusEarly = new MainViewModel(new FumbblBugClient(apiRoot: root));
        var statusStarting = chosenStatusEarly.StartAsync();
        chosenStatusEarly.GroupCategory = MainViewModel.StatusAxis;
        await statusStarting;
        Check(chosenStatusEarly.GroupCategory == MainViewModel.StatusAxis && Filled(chosenStatusEarly) == "Open:1,Retest:1",
            "a status axis chosen during startup survives the reports", chosenStatusEarly.GroupCategory + " " + Columns(chosenStatusEarly));
        _searchMode = "ok";

        // Which of the two startup calls answers first is network luck, so the opening axis may not
        // depend on it. Reports with no App tag, vocabulary served late: still App once both are in.
        _searchMode = "pair";
        _tagsMode = "slow";
        var lateVocabulary = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await lateVocabulary.StartAsync();
        Check(lateVocabulary.GroupCategory == MainViewModel.StatusAxis && Filled(lateVocabulary) == "Open:1,Retest:1", "a vocabulary that lands last leaves the axis alone", lateVocabulary.GroupCategory + " " + Columns(lateVocabulary));
        _tagsMode = "ok";

        // And the other order, with a choice made while the reports are still in flight: the app must
        // not put its own preference back over it when they arrive.
        _searchMode = "slow";
        var chosenEarly = new MainViewModel(new FumbblBugClient(apiRoot: root));
        var starting = chosenEarly.StartAsync();
        chosenEarly.GroupCategory = "Version";
        await starting;
        Check(chosenEarly.GroupCategory == "Version" && Filled(chosenEarly) == "2025:1,Ungrouped:1", "a category picked during startup survives the reports", chosenEarly.GroupCategory + " " + Columns(chosenEarly));
        _searchMode = "ok";

        // No vocabulary: categories come from the tags the loaded reports carry, and the board is the same.
        _tagsMode = "error";
        var degraded = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        await degraded.StartAsync();
        Check(string.Join(",", degraded.GroupCategories) == "Skill,Status", "categories derived from the reports themselves", string.Join(",", degraded.GroupCategories));
        Check(degraded.GroupCategory == MainViewModel.StatusAxis && Filled(degraded) == "Needs info:2,Accepted:3,Closed:1", "and the board looks no different", degraded.GroupCategory + " " + Columns(degraded));
        _tagsMode = "ok";

        // Nothing open: no columns, so the empty-state message has the window to itself.
        _searchMode = "none";
        var empty = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        await empty.StartAsync();
        Check(empty.BoardGroups.Count == 0 && empty.HasNoResults, "no reports, no columns", empty.BoardGroups.Count + "/" + empty.HasNoResults);
        Check(empty.GroupCategories.Count == 8 && empty.GroupCategory == MainViewModel.StatusAxis, "the picker still comes from the vocabulary", empty.GroupCategories.Count + "/" + empty.GroupCategory);
        _searchMode = "ok";
        Console.WriteLine();
    }

    /// <summary>A column's focus button: a filter that outlives the grouping, shown and removed as a pill.</summary>
    private static async Task SavedViewTests(string root)
    {
        Console.WriteLine("== saved views ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        await vm.StartAsync();
        Check(!vm.HasSavedViews && vm.CurrentView is null && vm.ViewsLabel == "Views", "no views to start with", vm.ViewsLabel);
        Check(!vm.SaveView("   ") && !vm.HasSavedViews, "a blank name saves nothing", string.Empty);

        // A view: Skill columns, Uncategorized pressed, the Ungrouped column focused, a search.
        vm.GroupCategory = "Skill";
        vm.AppTagButtons.Single(b => b.IsUncategorized).IsSelected = true;
        vm.BoardGroups[^1].FocusCommand.Execute(null);
        vm.SearchText = "root";
        vm.ApplySearch();
        var narrowed = vm.Bugs.Count;
        Check(vm.SaveView(" Triage ") && vm.CurrentView?.Name == "Triage" && vm.ViewsLabel == "Triage", "saving names the board's view, trimmed", vm.ViewsLabel);
        var triage = vm.FindView("TRIAGE");
        Check(triage is { GroupBy: "Skill", AppFilter: UserSettings.UncategorizedFilter, Search: "root" } && triage.Focus is ["notag:Skill"], "the view holds every filter, found whatever the case", triage?.ToString() ?? "null");

        // Changing any filter leaves the view; changing it back finds it again.
        vm.GroupCategory = MainViewModel.StatusAxis;
        Check(vm.CurrentView is null && vm.ViewsLabel == "Views", "regrouping leaves the view", vm.ViewsLabel);
        vm.GroupCategory = "Skill";
        Check(vm.CurrentView?.Name == "Triage", "and regrouping back is on it again", vm.ViewsLabel);
        vm.ShowDuplicates = true;
        Check(vm.CurrentView is null, "the Duplicates toggle is part of the view", string.Empty);
        vm.ShowDuplicates = false;
        vm.SearchText = "  ROOT ";
        vm.ApplySearch();
        Check(vm.CurrentView?.Name == "Triage", "a search differing only in spacing and case is the same view", vm.ViewsLabel);

        // A second view, then switching between the two.
        vm.ClearFiltersCommand.Execute(null);
        vm.AppTagButtons.Single(b => b.IsUncategorized).IsSelected = false;
        vm.GroupCategory = MainViewModel.StatusAxis;
        vm.SaveView("Everything");
        Check(vm.SavedViews.Select(v => v.Name).SequenceEqual(new[] { "Triage", "Everything" }) && vm.Bugs.Count == 6, "views list in the order saved", string.Join(",", vm.SavedViews.Select(v => v.Name)));

        vm.ApplyView(vm.FindView("Triage")!);
        Check(vm.GroupCategory == "Skill" && vm.Bugs.Count == narrowed && vm.SearchText == "root" && vm.CurrentView?.Name == "Triage", "applying a view brings back all of it", vm.GroupCategory + " " + vm.Bugs.Count + "/" + narrowed);
        Check(vm.AppTagButtons.Count(b => b.IsSelected) == 1 && vm.AppTagButtons.Single(b => b.IsSelected).IsUncategorized, "its app button shows pressed, and only it", string.Join(",", vm.AppTagButtons.Where(b => b.IsSelected).Select(b => b.Label)));
        Check(vm.ActiveFilters.Select(f => f.Label).SequenceEqual(new[] { "No Skill tag", "Search: root" }), "and its pills", string.Join(",", vm.ActiveFilters.Select(f => f.Label)));

        vm.ApplyView(vm.FindView("everything")!);
        Check(vm.GroupCategory == MainViewModel.StatusAxis && vm.Bugs.Count == 6 && !vm.HasActiveFilters && vm.AppTagButtons.All(b => !b.IsSelected) && vm.SearchText.Length == 0, "applying another view replaces every filter", vm.Bugs.Count + " " + string.Join(",", vm.ActiveFilters.Select(f => f.Label)));
        Check(vm.CurrentView?.Name == "Everything", "and the board is on it", vm.ViewsLabel);

        // Saving under a taken name replaces that view in its place.
        vm.GroupCategory = "Skill";
        vm.SaveView("triage");
        Check(vm.SavedViews.Count == 2 && vm.SavedViews[0].Name == "triage" && vm.SavedViews[0].Focus is null && vm.CurrentView == vm.SavedViews[0], "a taken name is replaced in place", string.Join(",", vm.SavedViews.Select(v => v.Name)));

        // A view asking for a grouping hidden from Group by shows it again.
        vm.SetCategoryHidden("Severity", true);
        var severity = vm.CaptureSettings().Views![0] with { Name = "By severity", GroupBy = "Severity" };
        vm.ApplyView(severity);
        Check(vm.GroupCategory == "Severity" && vm.GroupCategories.Contains("Severity"), "a hidden grouping comes back for the view", vm.GroupCategory ?? "null");

        // Remembered between runs; nameless and repeated names dropped on the way in.
        var captured = vm.CaptureSettings();
        Check(captured.Views is { Count: 2 }, "views are captured", captured.Views?.Count.ToString() ?? "null");
        var again = new MainViewModel(new FumbblBugClient(apiRoot: root), captured with
        {
            Views = captured.Views!.Concat(new[] { new SavedView { Name = " " }, new SavedView { Name = "EVERYTHING" } }).ToList(),
        });
        Check(again.SavedViews.Select(v => v.Name).SequenceEqual(new[] { "triage", "Everything" }), "and restored, without blank or repeated names", string.Join(",", again.SavedViews.Select(v => v.Name)));

        vm.DeleteView(vm.FindView("Everything")!);
        Check(vm.SavedViews.Count == 1 && vm.FindView("Everything") is null, "a view can be deleted", string.Join(",", vm.SavedViews.Select(v => v.Name)));
        Check(new MainViewModel().CaptureSettings().Views is null, "no views, nothing saved", string.Empty);

        // A view applied before the vocabulary arrives keeps its app filter until the buttons do.
        var early = new MainViewModel(new FumbblBugClient(apiRoot: root), ShowEveryCategory);
        early.ApplyView(new SavedView { Name = "FFB", AppFilter = "App / FFB" });
        await early.StartAsync();
        Check(early.AppTagButtons.SingleOrDefault(b => b.IsSelected)?.TagName == "App / FFB", "an early view's app button is pressed once it exists", string.Join(",", early.AppTagButtons.Where(b => b.IsSelected).Select(b => b.Label)));
    }

    private static async Task FocusTests(string root)
    {
        Console.WriteLine("== column focus and filter pills ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await vm.StartAsync();
        vm.GroupCategory = "Skill";
        Check(Filled(vm) == "Hypnotic Gaze:1,Nurgle's Rot:1,Take Root:1,Ungrouped:3", "starting board", Filled(vm));
        Check(vm.BoardGroups.All(g => g.CanFocus) && !vm.HasActiveFilters, "every column can be focused, no pills yet", string.Empty);

        vm.BoardGroups.Single(g => g.Title == "Hypnotic Gaze").FocusCommand.Execute(null);
        Check(vm.Bugs.Count == 1 && Filled(vm) == "Hypnotic Gaze:1", "focusing a column keeps only its reports", Filled(vm));
        Check(vm.ActiveFilters.Count == 1 && vm.ActiveFilters[0].Label == "Skill / Hypnotic Gaze", "and shows as a pill", string.Join(",", vm.ActiveFilters));
        Check(!vm.BoardGroups.Single(g => g.Title == "Hypnotic Gaze").CanFocus, "a column already focused offers no button", string.Empty);
        Check(vm.StatusText == "1 of 6 open reports", "the count says how much is left", vm.StatusText);

        vm.GroupCategory = MainViewModel.StatusAxis;
        Check(vm.Bugs.Count == 1 && vm.BoardGroups.Sum(g => g.Count) == 1, "regrouping keeps the focus", Columns(vm));
        Check(string.Join(",", vm.AppTagButtons.Select(b => b.CountText)) == "1,0,0,0", "app counts describe the focused reports", string.Join(",", vm.AppTagButtons.Select(b => b.CountText)));

        // Focus filters stack: a second one narrows within the first.
        vm.GroupCategory = "Skill";
        vm.ActiveFilters[0].RemoveCommand.Execute(null);
        Check(vm.Bugs.Count == 6 && !vm.HasActiveFilters, "the pill's X removes its filter", vm.Bugs.Count.ToString());
        vm.BoardGroups[^1].FocusCommand.Execute(null);
        Check(vm.Bugs.Count == 3 && vm.ActiveFilters[0].Label == "No Skill tag", "an Ungrouped column focuses on having none of the category", string.Join(",", vm.ActiveFilters));
        vm.GroupCategory = MainViewModel.StatusAxis;
        var before = vm.Bugs.Count;
        var first = vm.BoardGroups.First(g => g.Count > 0);
        first.FocusCommand.Execute(null);
        Check(vm.Bugs.Count == first.Count && vm.Bugs.Count <= before && vm.ActiveFilters.Count == 2 && vm.ActiveFilters[1].Label.StartsWith("Status: "), "focus filters stack", string.Join(",", vm.ActiveFilters) + " " + vm.Bugs.Count);
        Check(vm.HasSeveralFilters, "two pills offer Clear all", string.Empty);

        // The app filter combines with them, and isn't repeated as a pill.
        vm.AppTagButtons.Single(b => b.IsUncategorized).IsSelected = true;
        Check(vm.ActiveFilters.Count == 2, "a pressed app button is not a pill", string.Join(",", vm.ActiveFilters));
        vm.AppTagButtons.Single(b => b.IsUncategorized).IsSelected = false;

        // Remembered between runs, and restored in order.
        var captured = vm.CaptureSettings();
        Check(captured.Focus is { Count: 2 } && captured.Focus[0] == "notag:Skill" && captured.Focus[1].StartsWith("status:"), "focus filters are captured", string.Join("|", captured.Focus ?? Array.Empty<string>()));
        var again = new MainViewModel(new FumbblBugClient(apiRoot: root), captured);
        await again.StartAsync();
        Check(again.Bugs.Count == vm.Bugs.Count && again.ActiveFilters.Count == 2, "and restored", again.Bugs.Count + "/" + vm.Bugs.Count);

        vm.ClearFiltersCommand.Execute(null);
        Check(vm.Bugs.Count == 6 && !vm.HasActiveFilters && vm.FocusFilters.Count == 0, "Clear all removes every pill", vm.Bugs.Count.ToString());

        // A search is a pill too, removable the same way.
        vm.SearchText = "Take  ROOT";
        vm.ApplySearch();
        Check(vm.Bugs.Count == 1 && vm.ActiveFilters.Single().Label == "Search: take root", "the search shows as a pill", string.Join(",", vm.ActiveFilters.Select(f => f.Label)));
        vm.ActiveFilters[0].RemoveCommand.Execute(null);
        Check(vm.Bugs.Count == 6 && vm.SearchText.Length == 0 && !vm.HasActiveFilters, "and its X clears the box", vm.SearchText);

        Check(FocusFilter.Parse("tag:Skill / Dodge") == FocusFilter.ForTag("Skill / Dodge") && FocusFilter.Parse("status:") == FocusFilter.ForStatus(null), "focus filters round-trip as text", string.Empty);
        Check(FocusFilter.Parse("bogus") is null && FocusFilter.Parse("weird:x") is null && FocusFilter.Parse("tag: ") is null, "unreadable entries are dropped", string.Empty);
        Console.WriteLine();
    }

    /// <summary>Columns as <c>Title:Count</c>, in board order — the shortest honest description of a board.</summary>
    private static string Columns(MainViewModel vm) => string.Join(",", vm.BoardGroups.Select(g => g.Title + ":" + g.Count));

    /// <summary>Only the columns with cards in them: where the cards landed, without the empty drop targets.</summary>
    private static string Filled(MainViewModel vm) => string.Join(",", vm.BoardGroups.Where(g => g.Count > 0).Select(g => g.Title + ":" + g.Count));

    // ---------------------------------------------------------------- BBCode parser

    private static void LinkTests()
    {
        Console.WriteLine("== Links in text ==");

        static string Show(string text) => string.Join(" | ", BbCode.FindLinks(text).Select(p => p.Link is null ? "'" + p.Text + "'" : "<" + p.Text + ">"));

        Check(Show("see https://fumbbl.com/t/1263191 for it") == "'see ' | <https://fumbbl.com/t/1263191> | ' for it'", "an address in a sentence", Show("see https://fumbbl.com/t/1263191 for it"));
        Check(Show("(team https://fumbbl.com/t/1263191),") == "'(team ' | <https://fumbbl.com/t/1263191> | '),'", "a closing bracket and comma after it stay text", Show("(team https://fumbbl.com/t/1263191),"));
        Check(Show("https://en.wikipedia.org/wiki/Foo_(bar).") == "<https://en.wikipedia.org/wiki/Foo_(bar)> | '.'", "a bracket the address opened is kept, the full stop isn't", Show("https://en.wikipedia.org/wiki/Foo_(bar)."));
        Check(Show("https://fumbbl.com/p/match?id=4733591") == "<https://fumbbl.com/p/match?id=4733591>", "the whole text an address", Show("https://fumbbl.com/p/match?id=4733591"));
        Check(BbCode.FindLinks("go to www.fumbbl.com now")[1].Link?.ToString() == "https://www.fumbbl.com/", "www. is linked as https", Show("go to www.fumbbl.com now"));
        Check(Show("a https://x.com/1 and http://y.org/2") == "'a ' | <https://x.com/1> | ' and ' | <http://y.org/2>", "two in one line", Show("a https://x.com/1 and http://y.org/2"));
        Check(Show("broken https:// here and https://fumbbl.com/FUMBBL.php?page=match&id=") == "'broken https:// here and ' | <https://fumbbl.com/FUMBBL.php?page=match&id=>", "a bare scheme is left alone; an empty query value is kept", Show("broken https:// here and https://fumbbl.com/FUMBBL.php?page=match&id="));
        Check(Show("no links here") == "'no links here'" && BbCode.FindLinks(null).Count == 0, "plain text stays one piece", Show("no links here"));
        Check(Show("mail me@www.example.com") == "'mail me@www.example.com'", "not inside an email address", Show("mail me@www.example.com"));

        static string? Id(string url) => FumbblBugClient.BugIdFromUrl(new Uri(url));
        Check(Id("https://fumbbl.com/p/bugs?id/4530") == "4530", "the site's own bug link", Id("https://fumbbl.com/p/bugs?id/4530") ?? "null");
        Check(Id("https://fumbbl.com/p/bugs?id=4530") == "4530" && Id("http://www.fumbbl.com/p/bug?id=4530") == "4530" && Id("https://FUMBBL.com/p/Bugs?id/4530#c3") == "4530" && Id("https://fumbbl.com/p/bugs/4530") == "4530",
            "hand-typed spellings", Id("http://www.fumbbl.com/p/bug?id=4530") ?? "null");
        Check(Id(FumbblBugClient.BugPageUrl("4692")) == "4692", "round trip with the app's own link", string.Empty);
        Check(Id("https://fumbbl.com/p/match?id=4733591") is null && Id("https://fumbbl.com/p/bugs") is null && Id("https://fumbbl.com/p/bugsy?id=1") is null
              && Id("https://evil.example/p/bugs?id/4530") is null && Id("https://fumbbl.com.evil.example/p/bugs?id/4530") is null && Id("https://fumbbl.com/p/bugs?id/45x") is null,
            "other pages and other sites are not bug links", string.Empty);
        Check(FumbblBugClient.BugIdFromUrl(null) is null, "no address, no id", string.Empty);
        Console.WriteLine();
    }

    private static async Task LinkNavigationTests(string root)
    {
        Console.WriteLine("== Following bug links ==");
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await vm.StartAsync();

        // A report on the board opens like its card, and the one before is remembered.
        vm.Bugs.Single(b => b.Id == "4738").SelectCommand.Execute(null);
        Check(!vm.CanGoBack, "a card opened from the board has no Back", vm.BackLabel);
        await vm.OpenBugAsync("4739");
        Check(vm.IsDetailOpen && vm.SelectedBug?.Id == "4739" && ReferenceEquals(vm.SelectedBug, vm.Bugs.Single(b => b.Id == "4739")), "a linked report on the board opens its card", vm.SelectedBug?.Id ?? "none");
        Check(vm.CanGoBack && vm.BackLabel == "Back to #4738", "and Back names where it returns to", vm.BackLabel);

        // One that isn't on the board is fetched by number.
        await vm.OpenBugAsync("9001");
        Check(vm.SelectedBug?.Id == "9001" && vm.DetailBugId == "9001" && vm.DetailTitle == "Reroll that wasnt there" && !vm.Bugs.Any(b => b.Id == "9001"),
            "a report not on the board opens from its details", vm.DetailTitle);
        Check(vm.DetailStatusLabel.Length > 0 && vm.BackLabel == "Back to #4739", "with its status, and Back to the last one", vm.BackLabel);

        // Redraws don't swap it for a card that is on the board.
        vm.SearchText = "game";
        vm.ApplySearch();
        Check(vm.SelectedBug?.Id == "9001" && vm.IsDetailOpen, "a search leaves it open", vm.SelectedBug?.Id ?? "none");
        vm.SearchText = string.Empty;
        vm.ApplySearch();
        await vm.SearchAsync();
        Check(vm.SelectedBug?.Id == "9001", "so does a refresh", vm.SelectedBug?.Id ?? "none");

        // Back, twice, then nothing left.
        vm.GoBackCommand.Execute(null);
        Check(vm.SelectedBug?.Id == "4739" && ReferenceEquals(vm.SelectedBug, vm.Bugs.Single(b => b.Id == "4739")), "Back returns to the board's card (refreshed since)", vm.SelectedBug?.Id ?? "none");
        vm.GoBackCommand.Execute(null);
        Check(vm.SelectedBug?.Id == "4738" && !vm.CanGoBack, "and Back again to the start", vm.SelectedBug?.Id ?? "none");

        // A report linking to itself does nothing; a link that fails says so and keeps the pane.
        await vm.OpenBugAsync("4738");
        Check(!vm.CanGoBack, "a link to the open report adds nothing", vm.BackLabel);
        await vm.OpenBugAsync("888");
        Check(vm.SelectedBug?.Id == "4738" && vm.ErrorMessage.StartsWith("Couldn't open #888", StringComparison.Ordinal) && !vm.CanGoBack, "a report that can't be read leaves the pane as it was", vm.ErrorMessage);
        vm.ErrorMessage = string.Empty;

        // Shutting the pane forgets the trail; picking a card off the board starts a new one.
        await vm.OpenBugAsync("4739");
        vm.CloseDetailCommand.Execute(null);
        Check(!vm.CanGoBack, "closing the pane forgets the trail", vm.BackLabel);
        vm.Bugs.Single(b => b.Id == "4738").SelectCommand.Execute(null);
        await vm.OpenBugAsync("4739");
        vm.Bugs.Single(b => b.Id == "4440").SelectCommand.Execute(null);
        Check(!vm.CanGoBack && vm.SelectedBug?.Id == "4440", "a card off the board starts a fresh trail", vm.BackLabel);

        // With the pane shut, a link just opens the report, with nothing to go back to.
        vm.CloseDetailCommand.Execute(null);
        await vm.OpenBugAsync("4692");
        Check(vm.IsDetailOpen && vm.SelectedBug?.Id == "4692" && !vm.CanGoBack, "a link with the pane shut opens it", vm.SelectedBug?.Id ?? "none");
        Console.WriteLine();
    }

    private static async Task TranslationTests(string root)
    {
        Console.WriteLine("== Translation ==");
        var llm = new Uri(new Uri(root), "/api/llm").ToString(); // the fake server's address, beside the bug API

        // Addresses.
        Check(TranslationService.NormalizeBaseUrl(null) == TranslationService.DefaultBaseUrl && TranslationService.NormalizeBaseUrl("  ") == TranslationService.DefaultBaseUrl, "blank means OpenAI", TranslationService.NormalizeBaseUrl(null));
        Check(TranslationService.NormalizeBaseUrl("http://localhost:11434/v1/chat/completions/") == "http://localhost:11434/v1", "a pasted endpoint is cut back to its base", TranslationService.NormalizeBaseUrl("http://localhost:11434/v1/chat/completions/"));
        Check(TranslationService.IsAcceptableBaseUrl("https://api.example.com/v1", true, out _) && TranslationService.IsAcceptableBaseUrl("http://127.0.0.1:1234/v1", true, out _) && TranslationService.IsAcceptableBaseUrl("http://192.168.1.5:11434/v1", false, out _),
            "https, this PC, or plain http without a key", string.Empty);
        Check(!TranslationService.IsAcceptableBaseUrl("http://192.168.1.5:11434/v1", true, out var cleartext) && cleartext!.Contains("only sent over https", StringComparison.Ordinal), "a key is never sent over plain http to another machine", cleartext ?? string.Empty);
        Check(!TranslationService.IsAcceptableBaseUrl("ftp://x/v1", false, out _) && !TranslationService.IsAcceptableBaseUrl("not a url", false, out _), "other schemes and junk are refused", string.Empty);

        // The request, and the reply.
        var service = new TranslationService();
        Check(!service.IsConfigured, "off until configured", string.Empty);
        await CheckThrowsAsync(() => service.TranslateAsync("Hallo"), "translating while off says how to set it up", "Settings › Translation");
        service.Configure(llm, "test-model", "sk-test");
        _llmMode = "ok";
        var before = _llmRequests;
        var result = await service.TranslateAsync("Hallo [i]Welt[/i]");
        Check(result.Text == "[b]EN[/b] Hallo [i]Welt[/i]" && !result.WasEnglish, "the reply, with the model's thinking removed", result.Text);
        Check(_lastLlmAuth == "Bearer sk-test", "the key goes as a bearer token", _lastLlmAuth ?? "none");
        using (var sent = System.Text.Json.JsonDocument.Parse(_lastLlmBody))
        {
            var messages = sent.RootElement.GetProperty("messages");
            Check(sent.RootElement.GetProperty("model").GetString() == "test-model" && messages.GetArrayLength() == 2
                  && messages[0].GetProperty("role").GetString() == "system" && messages[0].GetProperty("content").GetString()!.Contains("BBCode", StringComparison.Ordinal)
                  && messages[1].GetProperty("content").GetString() == "Hallo [i]Welt[/i]",
                "model, instructions and the text as BBCode", _lastLlmBody);
            Check(!sent.RootElement.TryGetProperty("temperature", out _), "no temperature, which some models refuse", _lastLlmBody);
        }

        await service.TranslateAsync("Hallo [i]Welt[/i]");
        Check(_llmRequests - before == 1, "the same text again comes from memory", (_llmRequests - before).ToString());
        service.Configure(llm, "other-model", "sk-test");
        await service.TranslateAsync("Hallo [i]Welt[/i]");
        Check(_llmRequests - before == 2, "another model asks again", (_llmRequests - before).ToString());

        var english = await service.TranslateAsync("English: nothing to do");
        Check(english.WasEnglish, "English text comes back as already English", english.Text);

        service.Configure(llm, "test-model", null);
        await service.TranslateAsync("ohne Schlüssel");
        Check(_lastLlmAuth is null, "no key, no Authorization header", _lastLlmAuth ?? "none");

        _llmMode = "error";
        await CheckThrowsAsync(() => service.TranslateAsync("Fehler bitte"), "a refused key is explained", "refused the API key: Incorrect API key provided.");
        _llmMode = "empty";
        await CheckThrowsAsync(() => service.TranslateAsync("leer bitte"), "a reply without text is an error", "no text in it");
        _llmMode = "ok";
        service.Configure("http://192.0.2.1/v1", "m", "sk-test");
        await CheckThrowsAsync(() => service.TranslateAsync("nicht senden"), "a key isn't sent in the clear even if configured that way", "only sent over https");

        // The link on a text.
        service.Configure(llm, "test-model", null);
        var text = new TranslatableText("Hallo", service);
        Check(text.Shown == "Hallo" && text.LinkText == "💬" && text.LinkToolTip == "Translate this text to English.", "starts with the original, and a speech-bubble link", text.LinkText);
        await text.ToggleCommand.ExecuteAsync(null);
        Check(text.Shown == "[b]EN[/b] Hallo" && text.IsShowingTranslation && text.LinkText == "Show original", "the link swaps in the translation", text.Shown);
        Check(text.LinkToolTip.StartsWith("Machine translation.", StringComparison.Ordinal), "and says it's a machine translation", text.LinkToolTip);
        before = _llmRequests;
        await text.ToggleCommand.ExecuteAsync(null);
        await text.ToggleCommand.ExecuteAsync(null);
        Check(text.Shown == "[b]EN[/b] Hallo" && _llmRequests == before, "back and forth costs nothing more", (_llmRequests - before).ToString());
        var already = new TranslatableText("English: fine", service);
        await already.ToggleCommand.ExecuteAsync(null);
        Check(already.Shown == "English: fine" && already.LinkText == "Already in English", "English text says so and stays", already.LinkText);
        _llmMode = "error";
        var failing = new TranslatableText("kaputt", service);
        await failing.ToggleCommand.ExecuteAsync(null);
        Check(failing.Shown == "kaputt" && failing.LinkText == "Translation failed — retry" && failing.LinkToolTip.Contains("API key", StringComparison.Ordinal), "a failure keeps the original and explains in the tooltip", failing.LinkToolTip);
        _llmMode = "ok";
        await failing.ToggleCommand.ExecuteAsync(null);
        Check(failing.IsShowingTranslation && failing.Error.Length == 0, "and the retry works", failing.LinkText);

        // Settings: the key goes to the store, the rest to the settings file.
        var keys = new InMemoryCredentialStore();
        var fresh = new TranslationService();
        var settings = new TranslationSettingsViewModel(fresh, keys, null, null);
        Check(!fresh.IsConfigured && settings.ModelSetting is null && !settings.SaveCommand.CanExecute(null), "off, and Save needs a model", settings.StatusText);
        settings.BaseUrl = llm + "/chat/completions";
        settings.Model = " test-model ";
        settings.ApiKey = "sk-new";
        await settings.SaveCommand.ExecuteAsync(null);
        Check(fresh.IsConfigured && fresh.Model == "test-model" && fresh.BaseUrl == llm, "Save puts it in force", fresh.BaseUrl);
        Check(keys.Read()?.ClientSecret == "sk-new" && settings.ApiKey.Length == 0 && settings.HasSavedKey, "the key is stored and the box emptied", settings.KeyPlaceholder);
        Check(settings.StatusText.StartsWith("Works.", StringComparison.Ordinal) && settings.StatusText.Contains("[b]EN[/b]", StringComparison.Ordinal), "and a test sentence is translated", settings.StatusText);
        Check(settings.BaseUrlSetting == llm && settings.ModelSetting == "test-model", "address and model are what gets remembered", settings.BaseUrlSetting ?? "null");

        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { TranslationBaseUrl = llm, TranslationModel = "test-model" }, translationKey: keys);
        Check(vm.Translator.IsConfigured && vm.Translation.HasSavedKey, "restored next run, with the saved key", vm.Translation.StatusText);
        var captured = vm.CaptureSettings();
        Check(captured.TranslationBaseUrl == llm && captured.TranslationModel == "test-model", "and captured again on close", captured.TranslationModel ?? "null");
        Check(!System.Text.Json.JsonSerializer.Serialize(captured).Contains("sk-new", StringComparison.Ordinal), "the key never reaches the settings file", string.Empty);

        settings.ApiKey = string.Empty;
        settings.BaseUrl = "http://192.0.2.1/v1";
        await settings.SaveCommand.ExecuteAsync(null);
        Check(settings.StatusText.Contains("only sent over https", StringComparison.Ordinal) && fresh.BaseUrl == llm, "a saved key keeps a plain-http server elsewhere from being saved", settings.StatusText);

        settings.RemoveCommand.Execute(null);
        Check(!fresh.IsConfigured && keys.Read() is null && settings.ModelSetting is null && !settings.HasSavedKey, "Turn off forgets it all", settings.StatusText);
        Check(new MainViewModel().CaptureSettings().TranslationModel is null, "never set up, nothing saved", string.Empty);

        // In the pane: the report body and each written comment get a link, and empty entries go.
        await vm.StartAsync();
        vm.Bugs.Single(b => b.Id == "4738").SelectCommand.Execute(null);
        while (vm.IsDetailBusy)
        {
            await Task.Delay(20);
        }

        // (The fixture's first entry doesn't repeat the search text, so it stays in the thread.)
        Check(string.Join(",", vm.Comments.Select(c => c.Author)) == "Reporter,Helper", "an entry with nothing in it is left out of the thread", string.Join(",", vm.Comments.Select(c => c.Author)));
        Check(vm.DetailMeta.Contains("2 comments"), "and out of the count", vm.DetailMeta);
        var helper = vm.Comments[1];
        Check(helper.Text is { Original: "Hallo, das ist ein Fehler." } && ReferenceEquals(helper.Text!.Translator, vm.Translator), "a written comment has a Translate link", helper.Text?.Original ?? "none");
        Check(ReferenceEquals(vm.DetailText.Translator, vm.Translator) && vm.DetailText.Original == vm.DetailBody, "so does the report body", vm.DetailText.Original);
        await helper.Text!.ToggleCommand.ExecuteAsync(null);
        Check(helper.Text!.Shown == "[b]EN[/b] Hallo, das ist ein Fehler.", "and translates in place", helper.Text!.Shown);
        Check(BugCommentViewModel.IsEmpty(new BugComment()) && !BugCommentViewModel.IsEmpty(new BugComment { Note = "Added tags: X" }) && !BugCommentViewModel.IsEmpty(new BugComment { Images = new[] { 1 } }),
            "a tag-change line or a picture isn't empty", string.Empty);
        Console.WriteLine();
    }

    /// <summary>
    /// Virtual tags: working one out from a table, carrying it on the board and in the pane, never
    /// writing it, changing the definitions, remembering them, and the settings page that edits them.
    /// </summary>
    private static async Task VirtualTagTests(string root)
    {
        Console.WriteLine("== virtual tags ==");
        const string none = VirtualTagDefinition.NoTag;
        static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Table(params (string Row, string Column, string Value)[] cells) =>
            cells.GroupBy(cell => cell.Row).ToDictionary(group => group.Key, group => (IReadOnlyDictionary<string, string>)group.ToDictionary(cell => cell.Column, cell => cell.Value));

        // The rule on its own.
        var risk = new VirtualTagDefinition
        {
            Name = "Risk",
            Values = new[] { "Low", "Medium", "High" },
            RowCategory = "Complexity",
            ColumnCategory = "Severity",
            Cells = Table(("Low", "Game Breaking", "High"), ("High", "Game Breaking", "Medium"), ("Low", none, "Low"), ("High", "Aesthetics", "Bogus")),
        };
        static List<BugTag> Tags(params string[] labels) => labels.Select(label => new BugTag(label)).ToList();
        Check(risk.Evaluate(Tags("Complexity / Low", "Severity / Game Breaking")) == "High", "low complexity and a game-breaking bug: high", string.Empty);
        Check(risk.Evaluate(Tags("Complexity / High", "Severity / Game Breaking")) == "Medium", "the same bug, but hard: medium", string.Empty);
        Check(risk.Evaluate(Tags("Complexity / Low")) == "Low", "no tag in a category is a row or column of its own", string.Empty);
        Check(risk.Evaluate(Tags("Severity / Game Breaking")) is null, "an empty cell gives no tag", string.Empty);
        Check(risk.Evaluate(Tags("Complexity / High", "Severity / Aesthetics")) is null, "a cell naming a value that isn't one gives none", string.Empty);
        Check(risk.Evaluate(Tags("Complexity / low", "Severity / game breaking")) is null && risk.Evaluate(Tags("Complexity / Low", "Complexity / High", "Severity / Game Breaking")) == "High",
            "values match as spelled, and with two tags in a category the first counts", string.Empty);
        Check(risk.Evaluate(new List<BugTag> { new("Complexity / Low"), new("Severity / Game Breaking") { IsVirtual = true } }) == "Low", "a computed tag is never an input", string.Empty);
        Check(string.Join(",", risk.Labels) == "Risk / Low,Risk / Medium,Risk / High", "its tags, in value order", string.Join(",", risk.Labels));

        var bug = new BugSummary { Id = "1", Tags = Tags("Complexity / Low", "Severity / Game Breaking") };
        var once = VirtualTags.Apply(bug, new[] { risk });
        var twice = VirtualTags.Apply(once with { Tags = once.Tags!.Where(tag => tag.Label != "Severity / Game Breaking").ToList() }, new[] { risk });
        Check(string.Join("|", once.Tags!.Select(t => t.Label + (t.IsVirtual ? "*" : ""))) == "Complexity / Low|Severity / Game Breaking|Risk / High*", "applied after the real tags, marked computed", string.Join("|", once.Tags!));
        Check(string.Join("|", twice.Tags!.Select(t => t.Label)) == "Complexity / Low|Risk / Low", "worked out afresh when an input changes", string.Join("|", twice.Tags!));
        Check(VirtualTags.Apply(once, Array.Empty<VirtualTagDefinition>()).Tags!.Count == 2 && ReferenceEquals(VirtualTags.Apply(bug, Array.Empty<VirtualTagDefinition>()), bug), "no definitions, no computed tags", string.Empty);

        // The table's axes in level order, not the tracker's alphabetical one.
        Check(string.Join(",", VirtualTags.OrderByLevel(new[] { "High", "Low", "Medium", "Very High" })) == "Low,Medium,High,Very High", "levels in level order", string.Join(",", VirtualTags.OrderByLevel(new[] { "High", "Low", "Medium", "Very High" })));
        Check(string.Join(",", VirtualTags.OrderByLevel(new[] { "Critical", "Odd", "High", "Low" })) == "Low,High,Critical,Odd", "anything else after them", string.Join(",", VirtualTags.OrderByLevel(new[] { "Critical", "Odd", "High", "Low" })));
        Check(string.Join(",", VirtualTags.OrderByLevel(new[] { "Game Breaking", "Aesthetics", "Low" })) == "Game Breaking,Aesthetics,Low", "and words that aren't levels keep their order", string.Empty);

        // Remembered.
        var dir = Path.Combine(Path.GetTempPath(), "bugmanager-verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            store.Save(new UserSettings { VirtualTags = new[] { risk } });
            var back = store.Load().VirtualTags?.SingleOrDefault();
            Check(back is not null && back.Name == "Risk" && string.Join(",", back.Values) == "Low,Medium,High" && back.RowCategory == "Complexity" && back.Cell("Low", "Game Breaking") == "High" && back.Cell("Low", none) == "Low",
                "settings.json keeps a virtual tag, table and all", back?.Name ?? "nothing read");
            Check(File.ReadAllText(store.Path).Contains("\"virtualTags\""), "under virtualTags", string.Empty);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        // On the board: Priority from App against Severity (the fixtures have no Severity tags).
        var priority = new VirtualTagDefinition
        {
            Name = "Priority",
            Values = new[] { "Low", "Medium", "High" },
            RowCategory = "App",
            ColumnCategory = "Severity",
            Cells = Table(("FFB", none, "High"), ("Website", none, "Low")),
        };
        const string tokenUrl = "http://127.0.0.1:18077/api/oauth/token";
        var good = new OAuthClientCredentials(TestClientId, TestClientSecret);
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { TokenEndpoint = tokenUrl, VirtualTags = new[] { priority } }, new InMemoryCredentialStore(good));
        await vm.StartAsync();
        Check(vm.GroupCategories.Contains("Priority") && vm.CategoryToggles.Any(t => t.Name == "Priority"), "a virtual tag is a Group by choice", string.Join(",", vm.GroupCategories));
        Check(vm.Bugs.Single(b => b.Id == "4692").Bug.Tags!.Any(t => t.Label == "Priority / High" && t.IsVirtual), "reports carry it", string.Join(",", vm.Bugs.Single(b => b.Id == "4692").Bug.Tags!));
        vm.GroupCategory = "Priority";
        Check(Columns(vm) == "Low:2,Medium:0,High:3,Ungrouped:1", "its columns follow the values' order", Columns(vm));
        var card = vm.Bugs.Single(b => b.Id == "4633");
        var high = vm.BoardGroups.Single(g => g.Key == "Priority / High");
        var low = vm.BoardGroups.Single(g => g.Key == "Priority / Low");
        Check(vm.CanEdit && vm.DescribeMove(card, low, high) is null, "a virtual column takes no drops", vm.DescribeMove(card, low, high) ?? "null");

        // In the pane, and never written.
        card.SelectCommand.Execute(null);
        await WaitUntil(() => vm.HasDetail && !vm.IsDetailBusy, "the pane opens");
        var field = vm.DetailFields.SingleOrDefault(f => f.Title == "Priority");
        Check(field is { ValueText: "Low", CanEdit: false } && field.ToolTip.Contains("Computed from App and Severity"), "the pane shows it, says how it's worked out, and offers no menu", field?.ToString() ?? "no field");
        _writes.Clear();
        await vm.SetCategoryTagAsync(card, "Priority", "Priority / High");
        Check(_writes.Count == 0, "picking a virtual value sends nothing", string.Join(";", _writes.Select(w => w.Body)));
        await vm.SetCategoryTagAsync(card, "App", "App / FFB");
        Check(_writes.Count == 1 && _writes[0].Body == "comment=&addTags=162&removeTags=161&images=", "changing an input sends only the real tags", _writes.FirstOrDefault().Body ?? "nothing");
        Check(card.Bug.Tags!.Count(t => t.IsVirtual) == 1 && card.Bug.Tags!.Any(t => t.Label == "Priority / High") && Columns(vm) == "Low:1,Medium:0,High:4,Ungrouped:1",
            "and the computed tag follows at once", string.Join(",", card.Bug.Tags!) + " " + Columns(vm));
        Check(vm.DetailFields.Single(f => f.Title == "Priority").ValueText == "High", "in the pane too", vm.DetailFields.Single(f => f.Title == "Priority").ValueText);
        Check(vm.CaptureSettings().VirtualTags?.Single().Name == "Priority", "the definitions are remembered on closing", string.Empty);

        // The settings page.
        var page = vm.VirtualTagSettings;
        vm.OpenSettingsCommand.Execute(null);
        Check(vm.IsSettingsOpen && page.Tags.Count == 1 && page.Selected?.Name == "Priority" && !page.IsDirty, "the page shows what's in force", page.Selected?.Name ?? "nothing");
        var editor = page.Selected!;
        Check(string.Join(",", editor.ColumnHeaders) == "Aesthetics,Game Breaking,Rule Breaking,Server Crash,Turn Breaking,(none)" && string.Join(",", editor.Rows.Select(r => r.Heading)) == "FFB,FFBStats,Website,(none)",
            "the table runs over the categories' values, plus none", string.Join(",", editor.Rows.Select(r => r.Heading)) + " × " + string.Join(",", editor.ColumnHeaders));
        Check(editor.Rows[0].Cells[5].Value == "High" && editor.Rows[2].Cells[5].Value == "Low" && editor.Rows[1].Cells[0].Value == VirtualTagEditorViewModel.Blank, "its cells show the table", editor.Rows[0].Cells[5].Value);
        Check(editor.Rows[0].Cells[5].Shade == 1 && editor.Rows[2].Cells[5].Shade == 0 && editor.Rows[1].Cells[0].Shade < 0, "tinted from first to last value", editor.Rows[0].Cells[5].Shade.ToString());
        Check(string.Join(",", editor.Categories) == string.Join(",", vm.RealCategories()) && !editor.Categories.Contains("Priority"), "axes come from real categories only", string.Join(",", editor.Categories));

        editor.Rows[1].Cells[5].Value = "Medium"; // FFBStats, no severity
        Check(page.IsDirty && vm.Bugs.All(b => !b.Bug.Tags!.Any(t => t.Label == "Priority / Medium")), "an edit is a draft until applied", string.Empty);
        page.RevertCommand.Execute(null);
        Check(!page.IsDirty && page.Selected!.Rows[1].Cells[5].Value == VirtualTagEditorViewModel.Blank, "Revert goes back to what's in force", page.Selected!.Rows[1].Cells[5].Value);

        page.AddCommand.Execute(null);
        var added = page.Selected!;
        Check(added.Name == "Priority 2" && page.Tags.Count == 2 && page.IsDirty, "New picks a free name", added.Name);
        added.Name = "Skill";
        Check(page.Problem()?.Contains("already a category") == true, "a real category's name is refused", page.Problem() ?? "accepted");
        added.Name = "Priority";
        Check(page.Problem()?.Contains("Two virtual tags") == true, "so is a name used twice", page.Problem() ?? "accepted");
        added.Name = "Effort";
        added.RowCategory = "App";
        added.ColumnCategory = "App";
        Check(page.Problem()?.Contains("two different") == true, "rows and columns must differ", page.Problem() ?? "accepted");
        added.ColumnCategory = "Severity";
        added.ValuesText = " , ";
        Check(page.Problem()?.Contains("at least one value") == true, "and it needs values", page.Problem() ?? "accepted");
        Check(!page.TryApply() && page.StatusText.Contains("at least one value") && vm.VirtualTagDefinitions.Count == 1, "an invalid draft isn't applied, and says why", page.StatusText);
        added.ValuesText = "Small, Big";
        Check(string.Join(",", added.Choices) == "—,Small,Big", "the cells offer the values", string.Join(",", added.Choices));
        added.Rows[0].Cells[5].Value = "Big"; // FFB, no severity
        vm.CloseSettingsCommand.Execute(null);
        Check(!vm.IsSettingsOpen && !page.IsDirty && vm.VirtualTagDefinitions.Count == 2 && vm.GroupCategories.Contains("Effort"), "closing the settings applies a valid draft", string.Join(",", vm.VirtualTagDefinitions.Select(d => d.Name)));
        Check(vm.Bugs.Single(b => b.Id == "4692").Bug.Tags!.Any(t => t.Label == "Effort / Big"), "and the new tag is on the reports", string.Join(",", vm.Bugs.Single(b => b.Id == "4692").Bug.Tags!));

        // Taking one away.
        vm.OpenSettingsCommand.Execute(null);
        page.Selected = page.Tags.Single(t => t.Name == "Priority");
        page.DeleteCommand.Execute(null);
        Check(page.TryApply(), "deleting applies", page.StatusText);
        Check(vm.GroupCategory == MainViewModel.StatusAxis && !vm.GroupCategories.Contains("Priority") && !vm.CategoryToggles.Any(t => t.Name == "Priority"), "a board on a deleted tag moves to Status, and the tag leaves the menus", vm.GroupCategory ?? "null");
        Check(vm.Bugs.All(b => !b.Bug.Tags!.Any(t => t.Label.StartsWith("Priority", StringComparison.Ordinal))) && vm.DetailFields.All(f => f.Title != "Priority"), "and the reports and pane lose it", string.Empty);
        vm.CloseSettingsCommand.Execute(null);
        Console.WriteLine();
    }

    /// <summary>Writing comments: the request, the pane's box and its drafts, refusals, and being signed out.</summary>
    private static async Task DuplicateTests(string root)
    {
        Console.WriteLine("== duplicates ==");

        // The marker.
        Check(Duplicates.Parse(Duplicates.MarkerText("4692", "Reroll [b]x[/b]")) == (true, "4692"), "the marker the app writes reads back", Duplicates.MarkerText("4692", "Reroll [b]x[/b]"));
        Check(Duplicates.Parse("[b]Duplicate of #12[/b] — same replay") == (true, "12"), "a hand-written one, bold, with #number", string.Empty);
        Check(Duplicates.Parse("Duplicate of https://fumbbl.com/p/bugs?id/77\nsee also #5") == (true, "77"), "an address wins over a later #number", string.Empty);
        Check(Duplicates.Parse("No longer a duplicate of #12.") == (false, null), "the unmark", string.Empty);
        Check(Duplicates.Parse("I think this is a duplicate of #12") is null && Duplicates.Parse("Duplicate of something") is null, "only a comment that starts so, and names a report", string.Empty);
        BugComment Say(string text, string date) => new() { Comment = text, Date = DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture) };
        Check(Duplicates.OriginalOf("9", new[] { Say("Duplicate of #1", "2026-01-01"), Say("Duplicate of #2", "2026-01-02") }) == "2", "the latest marker wins", string.Empty);
        Check(Duplicates.OriginalOf("9", new[] { Say("Duplicate of #1", "2026-01-01"), Say("No longer a duplicate of #1.", "2026-01-02") }) is null, "an unmark after it clears it", string.Empty);
        Check(Duplicates.OriginalOf("9", new[] { Say("No longer a duplicate of #1.", "2026-01-03"), Say("Duplicate of #1", "2026-01-01") }) is null, "by date, not by list order", string.Empty);
        Check(Duplicates.OriginalOf("9", new[] { Say("Duplicate of #9", "2026-01-01") }) is null, "a report isn't its own duplicate", string.Empty);

        // The board: 4633 duplicates the open 4692, and 4440 duplicates 4739, which is closed.
        const string tokenUrl = "http://127.0.0.1:18077/api/oauth/token";
        var good = new OAuthClientCredentials(TestClientId, TestClientSecret);
        static string Thread(string text) => System.Text.Json.JsonSerializer.Serialize(new[] { new { id = "1", date = "2026-12-01 10:00:00", author = "Mod", authorId = "3", images = Array.Empty<int>(), comment = text, note = (string?)null } });
        _threads["4633"] = Thread("Duplicate of [url=https://fumbbl.com/p/bugs?id/4692]#4692 Reroll[/url]");
        _threads["4440"] = Thread("Duplicate of https://fumbbl.com/p/bugs?id/4739");
        _echoComments = true;
        try
        {
            var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { TokenEndpoint = tokenUrl }, new InMemoryCredentialStore(good));
            await vm.StartAsync();
            await vm.PosterReading;
            BugListItemViewModel Row(string id) => vm.Bugs.Concat(vm.BoardGroups.SelectMany(g => g.Bugs)).FirstOrDefault(b => b.Id == id) ?? throw new InvalidOperationException("#" + id + " isn't on the board");
            var original = Row("4692");
            Check(!vm.Bugs.Any(b => b.Id == "4633") && !vm.BoardGroups.SelectMany(g => g.Bugs).Any(b => b.Id == "4633"), "a duplicate of an open report leaves the board", string.Join(",", vm.Bugs.Select(b => b.Id)));
            Check(original.DuplicateCount == 1 && original.DuplicatesLabel == "+1 dup", "its original's card counts it", original.DuplicatesLabel);
            var orphan = Row("4440");
            Check(orphan.IsOrphanedDuplicate && orphan.DuplicateNote == "Original #4739 closed" && orphan.PlainDuplicateNote.Length == 0, "one whose original is closed stays on the board, flagged", orphan.DuplicateNote);
            Check(vm.StatusText.Contains("1 folded under its original") && vm.HasKnownDuplicates, "the status line says how many are folded", vm.StatusText);

            vm.ShowDuplicates = true;
            var shown = vm.Bugs.FirstOrDefault(b => b.Id == "4633");
            Check(shown is not null && shown.PlainDuplicateNote == "Duplicate of #4692" && !vm.StatusText.Contains("folded"), "Duplicates on puts it back, badged", shown?.DuplicateNote ?? "not shown");
            Check(vm.CaptureSettings().ShowDuplicates == true, "and is remembered", string.Empty);
            vm.ShowDuplicates = false;
            Check(vm.CaptureSettings().ShowDuplicates is null && !vm.Bugs.Any(b => b.Id == "4633"), "off folds it again", string.Empty);

            // The original's pane lists it, readable in place.
            original.SelectCommand.Execute(null);
            await WaitUntil(() => vm.DetailBugId == "4692" && !vm.IsDetailBusy, "the original opens");
            Check(vm.HasDetailDuplicates && vm.DetailDuplicates.Single().Id == "4633" && vm.DetailDuplicatesHeader == "Duplicates (1)" && !vm.HasDetailDuplicateOf, "its pane lists the duplicate", vm.DetailDuplicatesHeader);
            Check(vm.CanMarkDuplicate, "and it could itself be marked", string.Empty);
            var row = vm.DetailDuplicates.Single();
            row.ToggleCommand.Execute(null);
            await WaitUntil(() => row.Thread.Count == 1 && !row.IsLoading, "opening the row reads the duplicate's thread");
            Check(row.IsExpanded && row.Thread[0].Author == "Mod", "and shows it", row.Thread.FirstOrDefault()?.Author ?? "none");

            // The duplicate's pane, opened from there, stays open though it's off the board.
            row.OpenCommand.Execute(null);
            await WaitUntil(() => vm.DetailBugId == "4633" && !vm.IsDetailBusy, "the duplicate opens from its row");
            Check(vm.HasDetailDuplicateOf && vm.DetailDuplicateOf.StartsWith("Duplicate of #4692 · Reroll", StringComparison.Ordinal) && !vm.IsDetailDuplicateOrphaned && !vm.CanMarkDuplicate && vm.CanGoBack,
                "its pane says what it duplicates", vm.DetailDuplicateOf);
            vm.ShowDuplicates = true;
            vm.ShowDuplicates = false;
            Check(vm.IsDetailOpen && vm.DetailBugId == "4633", "and stays open when the board is redrawn", vm.DetailBugId);

            // Not a duplicate after all.
            _writes.Clear();
            await vm.UnmarkOpenDuplicateCommand.ExecuteAsync(null);
            Check(_writes.Count == 1 && _writes[0].Path == "/api/bug/postcomment/4633" && _writes[0].Body.StartsWith("comment=No+longer+a+duplicate+of+%234692.&addTags=&removeTags=", StringComparison.Ordinal),
                "unmarking posts a comment saying so", _writes.FirstOrDefault().Body ?? "nothing");
            Check(vm.Bugs.Any(b => b.Id == "4633") && original.DuplicateCount == 0 && !vm.HasDetailDuplicateOf && vm.DuplicateOriginalOf("4633") is null, "and it's back on the board", string.Join(",", vm.Bugs.Select(b => b.Id)));
            await WaitUntil(() => !vm.IsDetailBusy, "the thread reloads");
            Check(vm.DuplicateOriginalOf("4633") is null, "the reloaded thread agrees", vm.DuplicateOriginalOf("4633") ?? "null");

            // Card on card.
            var dup = Row("4633");
            Check(vm.DescribeDuplicateDrop(dup, original) == "Set as duplicate of #4692" && vm.DescribeDuplicateDrop(dup, dup) is null, "a card over another says what the drop does", vm.DescribeDuplicateDrop(dup, original) ?? "null");
            _writes.Clear();
            vm.ConfirmMarkDuplicate(dup, original);
            Check(vm.HasConfirmation && vm.Confirmation!.PrimaryLabel == "Mark as duplicate", "the drop asks first", vm.Confirmation?.Title ?? "no question");
            vm.CancelConfirmationCommand.Execute(null);
            Check(!vm.HasConfirmation && _writes.Count == 0, "Cancel sends nothing", string.Empty);
            vm.ConfirmMarkDuplicate(dup, original);
            await vm.ConfirmPrimaryCommand.ExecuteAsync(null);
            Check(_writes.Count == 1 && _writes[0].Path == "/api/bug/postcomment/4633" && _writes[0].Body.StartsWith("comment=Duplicate+of+%5Burl%3Dhttps%3A%2F%2Ffumbbl.com%2Fp%2Fbugs%3Fid%2F4692%5D%234692+Reroll+that+wasnt+there%5B%2Furl%5D&addTags=&removeTags=&images=", StringComparison.Ordinal),
                "marking posts the marker, no tag when the tracker has none", _writes.FirstOrDefault().Body ?? "nothing");
            Check(vm.DuplicateOriginalOf("4633") == "4692" && !vm.Bugs.Any(b => b.Id == "4633") && original.DuplicateCount == 1, "and folds it", string.Empty);
            await WaitUntil(() => !vm.IsDetailBusy, "the pane settles");
            Check(vm.DuplicateOriginalOf("4633") == "4692", "the thread, read again, says the same", vm.DuplicateOriginalOf("4633") ?? "null");
            Check(vm.DescribeMarkProblem("4692", "4633") is { } loop && loop.Contains("take that mark off"), "the other way round is refused", vm.DescribeMarkProblem("4692", "4633") ?? "allowed");

            // A duplicate of a duplicate hangs off the first original.
            _writes.Clear();
            await vm.MarkDuplicateAsync("4738", "4633");
            Check(vm.DuplicateOriginalOf("4738") == "4692" && _writes.Single().Body.Contains("bugs%3Fid%2F4692", StringComparison.Ordinal), "marking a duplicate of a duplicate points at the original", _writes.FirstOrDefault().Body ?? "nothing");
            Check(original.DuplicateCount == 2, "which now has two", original.DuplicatesLabel);

            // The box's suggestions.
            var byWords = vm.DuplicateCandidates("4440", "reroll");
            Check(byWords.Select(b => b.Id).FirstOrDefault() == "4692", "words find the original", string.Join(",", byWords.Select(b => b.Id)));
            var byNumber = vm.DuplicateCandidates("4440", "#9001");
            Check(byNumber.Count == 1 && byNumber[0].Id == "9001", "a number off the board can still be named", string.Join(",", byNumber.Select(b => b.Id)));
            Check(!vm.DuplicateCandidates("4440", "46").Any(b => b.Id == "4633"), "duplicates aren't offered as originals", string.Empty);

            // Closing the original asks about its duplicates; one of them can't be closed.
            _writes.Clear();
            await vm.SetStatusAsync(original, "closed");
            Check(vm.HasConfirmation && _writes.Count == 0 && vm.Confirmation!.PrimaryLabel == "Close all 3" && vm.Confirmation.SecondaryLabel == "Only #4692", "closing an original asks first", vm.Confirmation?.Message ?? "no question");
            _failWritesFor["4738"] = true;
            await vm.ConfirmPrimaryCommand.ExecuteAsync(null);
            _failWritesFor.Clear();
            var paths = string.Join(" ", _writes.Select(w => w.Path.Replace("/api/bug/", string.Empty)));
            Check(paths.StartsWith("setstatus/4692/closed ", StringComparison.Ordinal) && paths.Contains("setstatus/4633/closed postcomment/4633", StringComparison.Ordinal) && paths.Contains("setstatus/4738/closed", StringComparison.Ordinal) && _writes.Count == 4,
                "the original first, then each duplicate, closed and told why", paths);
            var told = _writes.Single(w => w.Path == "/api/bug/postcomment/4633").Body;
            Check(told.StartsWith("comment=Closed+together+with+%234692", StringComparison.Ordinal), "the comment names the original", told);
            Check(Format.IsClosed(original.Bug.Status) && Format.IsClosed(Row("4633").Bug.Status), "those that went through are closed", string.Empty);
            var stuck = Row("4738");
            Check(!Format.IsClosed(stuck.Bug.Status) && stuck.IsOrphanedDuplicate && vm.ErrorMessage.Contains("#4738") && vm.ErrorMessage.StartsWith("#4692 is closed", StringComparison.Ordinal),
                "one that failed is named, and stays on the board flagged", vm.ErrorMessage);

            // Only the original.
            var vm2 = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { TokenEndpoint = tokenUrl }, new InMemoryCredentialStore(good));
            _threads["4633"] = Thread("Duplicate of #4692");
            await vm2.StartAsync();
            await vm2.PosterReading;
            var original2 = vm2.Bugs.Single(b => b.Id == "4692");
            _writes.Clear();
            await vm2.SetStatusAsync(original2, "closed");
            await vm2.ConfirmSecondaryCommand.ExecuteAsync(null);
            Check(_writes.Count == 1 && _writes[0].Path == "/api/bug/setstatus/4692/closed" && vm2.Bugs.Single(b => b.Id == "4633").IsOrphanedDuplicate, "Only closes the original, and its duplicate comes back flagged", string.Join(";", _writes.Select(w => w.Path)));
        }
        finally
        {
            _echoComments = false;
            _posted.Clear();
            _threads.Clear();
        }
    }

    private static async Task CommentTests(string root)
    {
        Console.WriteLine("== writing comments ==");
        const string tokenUrl = "http://127.0.0.1:18077/api/oauth/token";
        var good = new OAuthClientCredentials(TestClientId, TestClientSecret);

        // The client on its own.
        var anonymous = new FumbblBugClient(apiRoot: root);
        var signedOut = await Catch(() => anonymous.PostCommentAsync("4692", "hello"));
        Check(signedOut is FumbblApiException && signedOut.Message.Contains("Sign in"), "a comment needs an account", signedOut?.Message ?? "no error");
        var client = new FumbblBugClient(apiRoot: root) { Auth = new OAuthTokenProvider(good, tokenUrl) };
        var blank = await Catch(() => client.PostCommentAsync("4692", "  \n "));
        Check(blank is ArgumentException, "a blank comment isn't sent", blank?.GetType().Name ?? "no error");
        _writes.Clear();
        await client.PostCommentAsync("4692", "  Fixed in [b]1.2[/b]/now\n");
        Check(_writes.Count == 1 && _writes[0].Path == "/api/bug/postcomment/4692" && _writes[0].Body == "comment=Fixed+in+%5Bb%5D1.2%5B%2Fb%5D%2Fnow&addTags=&removeTags=&images=" && _writes[0].Authorization!.StartsWith("Bearer tok-"),
            "postcomment with the trimmed text and no tag changes, signed", _writes.FirstOrDefault().Body ?? "nothing sent");

        // The pane, signed in.
        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root), new UserSettings { TokenEndpoint = tokenUrl }, new InMemoryCredentialStore(good));
        await vm.StartAsync();
        var card = vm.Bugs.Single(b => b.Id == "4633");
        var other = vm.Bugs.First(b => b.Id != "4633");
        card.SelectCommand.Execute(null);
        await WaitUntil(() => vm.HasDetail && !vm.IsDetailBusy, "the pane opens");
        Check(!vm.PostCommentCommand.CanExecute(null), "nothing written, nothing to post", string.Empty);
        vm.NewComment = "   ";
        Check(!vm.PostCommentCommand.CanExecute(null), "nor with only spaces", string.Empty);

        // Drafts follow their report.
        vm.NewComment = "half a thought";
        Check(vm.PostCommentCommand.CanExecute(null) && vm.HasDraft("4633"), "text makes it postable", string.Empty);
        other.SelectCommand.Execute(null);
        await WaitUntil(() => vm.DetailBugId == other.Id && !vm.IsDetailBusy, "another report opens");
        Check(vm.NewComment.Length == 0 && vm.HasDraft("4633") && !vm.HasDraft(other.Id), "another report has its own, empty box; the draft waits", vm.NewComment);
        card.SelectCommand.Execute(null);
        await WaitUntil(() => vm.DetailBugId == "4633" && !vm.IsDetailBusy, "back to the first");
        Check(vm.NewComment == "half a thought", "and comes back with its report", vm.NewComment);
        vm.CloseDetailCommand.Execute(null);
        await WaitUntil(() => !vm.HasDetail, "the pane closes");
        card.SelectCommand.Execute(null);
        await WaitUntil(() => vm.DetailBugId == "4633" && !vm.IsDetailBusy, "and reopens");
        Check(vm.NewComment == "half a thought", "closing the pane keeps it too", vm.NewComment);

        // A refusal keeps the text.
        _writeMode = "error";
        await vm.PostCommentCommand.ExecuteAsync(null);
        _writeMode = "ok";
        Check(vm.CommentError.Contains("You may not change") && vm.NewComment == "half a thought" && !vm.IsSaving && !vm.IsPostingComment, "a refusal says why under the box and keeps the text", vm.CommentError);

        // Posting.
        var posts = card.Bug.NumPosts;
        var reads = _commentReads;
        _writes.Clear();
        vm.NewComment = "Confirmed on [i]Firefox[/i].";
        Check(vm.CommentError.Length > 0, "the error stays while you edit", string.Empty);
        await vm.PostCommentCommand.ExecuteAsync(null);
        Check(_writes.Count == 1 && _writes[0].Path == "/api/bug/postcomment/4633" && _writes[0].Body.StartsWith("comment=Confirmed+on+%5Bi%5DFirefox%5B%2Fi%5D.&", StringComparison.Ordinal), "the pane posts to the open report", _writes.FirstOrDefault().Body ?? "nothing sent");
        Check(vm.NewComment.Length == 0 && vm.CommentError.Length == 0 && !vm.HasDraft("4633"), "once accepted the box empties and the draft is gone", vm.NewComment);
        await WaitUntil(() => !vm.IsDetailBusy, "the thread reloads");
        Check(_commentReads > reads && card.Bug.NumPosts == posts + 1 && vm.DetailBugId == "4633", "the thread is read again to show it, and the card counts it", (_commentReads - reads) + " reads, " + card.Bug.NumPosts + " posts");

        // Pictures: the upload on its own.
        Check(FumbblBugClient.ParseImageId("123") == 123 && FumbblBugClient.ParseImageId(" \"124\" ") == 124 && FumbblBugClient.ParseImageId("{\"id\":125}") == 125 && FumbblBugClient.ParseImageId("{\"id\":\"126\"}") == 126,
            "an upload's id is read as a number, a quoted number or an object's id", string.Empty);
        Check(FumbblBugClient.ParseImageId("0") is null && FumbblBugClient.ParseImageId("nope") is null && FumbblBugClient.ParseImageId("{}") is null, "and anything else isn't an id", string.Empty);
        var anonymousUpload = await Catch(() => anonymous.UploadImageAsync(new byte[] { 1 }, "a.png", "image/png"));
        Check(anonymousUpload is FumbblApiException && anonymousUpload.Message.Contains("Sign in"), "uploading needs an account", anonymousUpload?.Message ?? "no error");
        _uploads.Clear();
        var uploaded = await client.UploadImageAsync(Encoding.ASCII.GetBytes("PNGDATA-shot"), "shot.png", "image/png");
        var upload = _uploads.Single();
        Check(uploaded > 7000 && upload.ContentType.StartsWith("multipart/form-data", StringComparison.Ordinal) && upload.Authorization!.StartsWith("Bearer tok-", StringComparison.Ordinal),
            "image/upload is a signed multipart post, answered with the picture's id", upload.ContentType);
        Check(upload.Body.Contains("name=qqfile") && upload.Body.Contains("filename=shot.png") && upload.Body.Contains("Content-Type: image/png") && upload.Body.Contains("PNGDATA-shot"),
            "the picture goes as qqfile, with its name and type", Snip(upload.Body));
        _uploadMode = "error";
        var badUpload = await Catch(() => client.UploadImageAsync(new byte[] { 1 }, "a.png", "image/png"));
        _uploadMode = "html";
        var htmlUpload = await Catch(() => client.UploadImageAsync(new byte[] { 1 }, "a.png", "image/png"));
        _uploadMode = "ok";
        Check(badUpload is FumbblApiException && badUpload.Message.Contains("isn't a picture") && htmlUpload is FumbblApiException, "a refused upload says why", badUpload?.Message ?? "no error");
        _writes.Clear();
        await client.PostCommentAsync("4692", "Look", new long[] { 11, 12 });
        await client.PostCommentAsync("4692", "  ", new long[] { 13 });
        Check(_writes.Count == 2 && _writes[0].Body == "comment=Look&addTags=&removeTags=&images=11%2C12" && _writes[1].Body == "comment=&addTags=&removeTags=&images=13",
            "the comment names its pictures, comma-separated, and pictures alone are a comment", string.Join(" / ", _writes.Select(w => w.Body)));

        // Pictures in the pane.
        Check(vm.AddPendingImage(Encoding.ASCII.GetBytes("PNGDATA-one"), "image/png") is { FileName: "pasted-1.png" } && vm.HasPendingImages && vm.PostCommentCommand.CanExecute(null),
            "a pasted picture joins the comment, and a picture alone can be posted", vm.PendingImages.FirstOrDefault()?.Label ?? "none");
        vm.AddPendingImage(Encoding.ASCII.GetBytes("PNGDATA-two"), "image/jpeg", "photo.jpg");
        Check(string.Join(",", vm.PendingImages.Select(i => i.FileName)) == "pasted-1.png,photo.jpg" && vm.PendingImages[1].Label == "photo.jpg  ·  11 B", "named and sized", vm.PendingImages[1].Label);
        other.SelectCommand.Execute(null);
        await WaitUntil(() => vm.DetailBugId == other.Id && !vm.IsDetailBusy, "another report opens");
        Check(!vm.HasPendingImages && vm.HasDraft("4633"), "another report's comment has no pictures; these wait with the draft", string.Empty);
        card.SelectCommand.Execute(null);
        await WaitUntil(() => vm.DetailBugId == "4633" && !vm.IsDetailBusy, "back to the first");
        Check(vm.PendingImages.Count == 2, "and come back with it", vm.PendingImages.Count.ToString());
        vm.PendingImages[0].RemoveCommand.Execute(null);
        Check(vm.PendingImages.Single().FileName == "photo.jpg", "✕ takes one off", string.Join(",", vm.PendingImages));
        vm.AddPendingImage(Encoding.ASCII.GetBytes("PNGDATA-three"), "image/png");

        // A failed upload: nothing posted, everything kept.
        _uploads.Clear();
        _writes.Clear();
        _uploadMode = "error";
        await vm.PostCommentCommand.ExecuteAsync(null);
        _uploadMode = "ok";
        Check(_writes.Count == 0 && vm.PendingImages.Count == 2 && vm.CommentError.Contains("isn't a picture") && vm.PendingImages.All(i => i.UploadedId is null), "a refused picture posts nothing and keeps the draft", vm.CommentError);

        // Uploaded, but the comment refused: the retry doesn't upload again.
        vm.NewComment = "Screenshots attached.";
        _uploads.Clear();
        _writeMode = "error";
        await vm.PostCommentCommand.ExecuteAsync(null);
        _writeMode = "ok";
        var ids = vm.PendingImages.Select(i => i.UploadedId).ToList();
        Check(_uploads.Count == 2 && ids.All(id => id is not null) && vm.CommentError.Contains("You may not change") && vm.NewComment == "Screenshots attached.", "the pictures went up; the comment didn't; all is kept", vm.CommentError);
        _uploads.Clear();
        _writes.Clear();
        await vm.PostCommentCommand.ExecuteAsync(null);
        Check(_uploads.Count == 0 && _writes.Count == 1 && _writes[0].Body == "comment=Screenshots+attached.&addTags=&removeTags=&images=" + ids[0] + "%2C" + ids[1],
            "the retry sends the comment with the same pictures, without uploading them again", _writes.FirstOrDefault().Body ?? "nothing");
        Check(!vm.HasPendingImages && vm.NewComment.Length == 0 && !vm.HasDraft("4633") && vm.PostCommentLabel == "Post comment", "posted: the draft is empty", string.Empty);
        await WaitUntil(() => !vm.IsDetailBusy, "the thread reloads");

        // Signed out.
        var outVm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await outVm.StartAsync();
        outVm.Bugs.Single(b => b.Id == "4633").SelectCommand.Execute(null);
        await WaitUntil(() => outVm.HasDetail && !outVm.IsDetailBusy, "a signed-out pane opens");
        outVm.NewComment = "hello";
        Check(!outVm.CanEdit && !outVm.PostCommentCommand.CanExecute(null), "signed out, nothing can be posted", string.Empty);
        Console.WriteLine();
    }

    private static async Task LinkGraphTests(string root)
    {
        Console.WriteLine("== Linked reports ==");

        // Finding bug links in BBCode.
        static string Ids(string bbcode) => string.Join(",", BbCode.BugIds(bbcode).OrderBy(id => id));
        Check(Ids("see https://fumbbl.com/p/bugs?id/4530, and [url=https://fumbbl.com/p/bugs?id=4673]that one[/url]") == "4530,4673", "text addresses and [url] tags", Ids("see https://fumbbl.com/p/bugs?id/4530, and [url=https://fumbbl.com/p/bugs?id=4673]that one[/url]"));
        Check(Ids("[url=/p/bugs?id/4696]relative[/url] [url]https://fumbbl.com/p/bugs?id/12[/url] [b]https://fumbbl.com/p/bugs?id/13[/b]") == "12,13,4696", "relative, bare [url] and inside other markup", Ids("[url=/p/bugs?id/4696]relative[/url] [url]https://fumbbl.com/p/bugs?id/12[/url] [b]https://fumbbl.com/p/bugs?id/13[/b]"));
        Check(Ids("https://fumbbl.com/p/match?id=4733591 https://fumbbl.com/t/1263191") == string.Empty && BbCode.BugIds(null).Count == 0, "other pages aren't bug links", string.Empty);

        var vm = new MainViewModel(new FumbblBugClient(apiRoot: root));
        await vm.StartAsync();
        await vm.PosterReading;

        // 4739's thread links to 4692 (on the board) and 9001 (not), and to itself, which is ignored.
        Check(string.Join(",", vm.OutgoingLinks("4739").OrderBy(id => id)) == "4692,9001", "a thread's links are remembered, without itself", string.Join(",", vm.OutgoingLinks("4739")));
        Check(string.Join(",", vm.LinksOf("4692").Select(l => l.Id + ":" + l.Direction)) == "4739:Incoming", "and show on the other side too", string.Join(",", vm.LinksOf("4692").Select(l => l.Id + ":" + l.Direction)));

        vm.Bugs.Single(b => b.Id == "4739").SelectCommand.Execute(null);
        await WaitWhile(() => vm.IsDetailBusy);
        await vm.LinkLookups;
        Check(vm.HasLinkedReports && vm.LinkedReportsHeader == "Linked reports (2)", "the pane lists them", vm.LinkedReportsHeader);
        var onBoard = vm.LinkedReports[0];
        var offBoard = vm.LinkedReports[1];
        Check(onBoard.Number == "#4692" && onBoard.Title == "Reroll that wasnt there" && onBoard.DirectionText == "mentioned here" && onBoard.StatusLabel.Length > 0,
            "a report on the board, with its title and status", onBoard.ToString());
        Check(offBoard.Number == "#9001" && offBoard.Title == "Reroll that wasnt there", "one that isn't is looked up for its title", offBoard.ToString());

        // The other side: 4692's pane lists 4739 as linking to it. Clicking opens it, with Back.
        vm.Bugs.Single(b => b.Id == "4692").SelectCommand.Execute(null);
        await WaitWhile(() => vm.IsDetailBusy);
        Check(vm.LinkedReports.Count == 1 && vm.LinkedReports[0].Number == "#4739" && vm.LinkedReports[0].DirectionText == "mentions this report", "the link shows on the linked report's page", string.Join(" | ", vm.LinkedReports));
        vm.LinkedReports[0].OpenCommand.Execute(null);
        await WaitWhile(() => vm.SelectedBug?.Id != "4739");
        Check(vm.SelectedBug?.Id == "4739" && vm.BackLabel == "Back to #4692", "clicking a linked report opens it, with Back", vm.BackLabel);

        Check(new LinkedReportViewModel("1", "t", null, LinkDirection.Both, _ => { }).DirectionText == "linked both ways", "a link written on both sides says so", string.Empty);
        var pill = new LinkedReportViewModel("4530", "Plague Ridden", "accepted", LinkDirection.Incoming, _ => { }, "2026-05-01", "App / Website");
        Check(pill.DirectionGlyph != new LinkedReportViewModel("1", "t", null, LinkDirection.Outgoing, _ => { }).DirectionGlyph && pill.DirectionGlyph != new LinkedReportViewModel("1", "t", null, LinkDirection.Both, _ => { }).DirectionGlyph,
            "each direction has its own icon", string.Empty);
        var tip = pill.ToolTip.Split('\n');
        Check(tip.Length == 5 && tip[0] == "#4530  Plague Ridden" && tip[1] == "Accepted  ·  filed 2026-05-01" && tip[2] == "App / Website" && tip[3] == "It links to this report.",
            "hovering a pill gives title, status, date, tags and direction", pill.ToolTip.Replace("\n", " / "));
        var bare = new LinkedReportViewModel("9001", null, null, LinkDirection.Outgoing, _ => { });
        Check(bare.ToolTip == "#9001  …\nThis report links to it.\nClick to open it here.", "an unknown report's tooltip skips what isn't known", bare.ToolTip.Replace("\n", " / "));

        // A report with no links has no section.
        vm.Bugs.Single(b => b.Id == "4633").SelectCommand.Execute(null);
        await WaitWhile(() => vm.IsDetailBusy);
        Check(!vm.HasLinkedReports && vm.LinkedReports.Count == 0, "no links, no section", vm.LinkedReportsHeader);

        // Closing the pane empties the list; the graph itself stays.
        vm.CloseDetailCommand.Execute(null);
        Check(vm.LinkedReports.Count == 0 && vm.OutgoingLinks("4739").Count == 2, "closing the pane empties the list, not the graph", string.Empty);
        Console.WriteLine();
    }

    /// <summary>Lets the UI thread run until <paramref name="condition"/> stops holding, for up to five seconds.</summary>
    private static async Task WaitWhile(Func<bool> condition)
    {
        for (var i = 0; i < 250 && condition(); i++)
        {
            await Task.Delay(20);
        }
    }

    private static void ParserTests()
    {
        Console.WriteLine("== BBCode parser ==");

        CheckDump("[b]bold[/b]", "Bold[Text(bold)]", "bold");
        CheckDump("[b]a [i]b[/i] c", "Bold[Text(a ),Italic[Text(b)],Text( c)]", "nested plus implicit close");
        CheckDump("keep [shrug] literal", "Text(keep [shrug] literal)", "unknown tag stays literal");
        CheckDump("[/b]stray", "Text([/b]stray)", "stray closer stays literal");
        CheckDump("[b][b]x[/b]", "Bold[Bold[Text(x)]]", "reopened tag nests");
        CheckDump("a\nb", "Text(a\nb)", "newlines survive in text");
        CheckDump("fish &amp; chips", "Text(fish & chips)", "entity decoded");
        CheckDump("a &nbsp;b", "Text(a  b)", "nbsp decoded");
        CheckDump("[quote=Bob]hi[/quote]", "Quote[Text(hi)]", "quote with author");
        CheckDump("[list][*]one[*]two[/list]", "List[ListItem[Text(one)],ListItem[Text(two)]]", "list items");
        CheckDump("stray [*] item", "Text(stray [*] item)", "asterisk outside a list stays literal");
        CheckDump("[list][*][b]one[*]two[/list]", "List[ListItem[Bold[Text(one)]],ListItem[Text(two)]]", "unclosed tag in a list item ends with the item");
        CheckDump("[color=#FF0000]red[/color]", "Color[Text(red)]", "colour");
        CheckDump("[size=5]big[/size]", "Size[Text(big)]", "size");
        CheckDump("[img]784139[/img]x", "Image(784139),Text(x)", "image is a leaf");
        CheckDump("[b][img]5[/img][/b]", "Bold[Image(5)]", "image inside bold");
        CheckDump("[code]a [b]b[/b][/code]", "Code[Text(a [b]b[/b])]", "code body is raw");
        CheckDump("[b]unclosed", "Bold[Text(unclosed)]", "unclosed tag closes at end");
        CheckDump("[b]x[/i]", "Bold[Text(x[/i])]", "mismatched closer is literal");
        CheckDump("", "", "empty input");
        CheckDump(null!, "", "null input");
        CheckDump("[123] not a tag", "Text([123] not a tag)", "digits are not a tag name");
        CheckDump("[bverylongtagname]x[/bverylongtagname]", "Text([bverylongtagname]x[/bverylongtagname])", "over-long tag name is literal");
        CheckDump("7x[", "Text(7x[)", "trailing bracket survives");
        CheckDump("[b][u][i]mixed[/i][/u][/b]", "Bold[Underline[Italic[Text(mixed)]]]", "three levels");
        CheckDump("<script>alert(1)</script>", "Text(<script>alert(1)</script>)", "angle brackets are just text");
        CheckDump("[img]x[/img]", "Image(x)", "unclosed img body still captured");

        Check(Shape("[url=https://fumbbl.com/x]site[/url]") == "Link[Text(site)]", "link with argument", Shape("[url=https://fumbbl.com/x]site[/url]"));
        Check(Arg("[url=https://fumbbl.com/x]site[/url]") == "https://fumbbl.com/x", "link target", Arg("[url=https://fumbbl.com/x]site[/url]") ?? "null");
        Check(Shape("[url]https://x.com/y[/url]") == "Link[Text(https://x.com/y)]", "bare url tag", Shape("[url]https://x.com/y[/url]"));
        Check(Arg("[url]https://x.com/y[/url]") is null, "bare url has no argument", Arg("[url]https://x.com/y[/url]") ?? "null");
        Check(Arg("[quote=Alice]q[/quote]") == "Alice", "quote author kept", Arg("[quote=Alice]q[/quote]") ?? "null");
        Check(Scale("[size=5]x[/size]") > 1.4 && Scale("[size=1]x[/size]") < 1, "size scales", Scale("[size=5]x[/size]") + "/" + Scale("[size=1]x[/size]"));
        Check(Scale("[size=abc]x[/size]") is null, "bad size ignored", Scale("[size=abc]x[/size]")?.ToString() ?? "null");
        Check(Block("[quote]q[/quote]") && Block("[list][*]a[/list]") && !Block("[b]x[/b]"), "block tags marked", string.Empty);

        // Hostile input must not throw or hang.
        Check(DumpAll(BbCode.Parse(string.Concat(Enumerable.Repeat("[b]", 400)) + "x")).Length > 0, "400 nested tags survive", string.Empty);
        Check(BbCode.Parse("[url=" + new string('z', 5000) + "]x[/url]") is not null, "oversized argument survives", string.Empty);
        Check(BbCode.Parse(new string('[', 2000)) is not null, "unbalanced brackets survive", string.Empty);
        Check(BbCode.Parse(string.Concat(Enumerable.Repeat("[i]a", 40000))).Count > 0, "long input handled, not fatal", string.Empty);
        Check(BbCode.Parse(new string('q', 400_000)).Count == 1, "input length capped", BbCode.Parse(new string('q', 400_000)).Count.ToString());
        Check(BbCode.Parse("[b]x[/b]").Count == 1, "single node", string.Empty);
        Check(BbCode.ToPlainText(string.Concat(Enumerable.Repeat("[b]x", 20000)), 60).Length <= 61, "plain text of deep input stays bounded", string.Empty);

        // Plain text flattening, used for list previews.
        Check(BbCode.ToPlainText("[b]Hello[/b]\n\nthere   [url=x]link[/url] [img]9[/img]") == "Hello there link [image]", "plain text collapse", BbCode.ToPlainText("[b]Hello[/b]\n\nthere   [url=x]link[/url] [img]9[/img]"));
        Check(BbCode.ToPlainText(null) == string.Empty, "plain text of null", "n/a");
        Check(BbCode.ToPlainText("   ") == string.Empty, "plain text of blanks", "n/a");
        Check(BbCode.ToPlainText("x", 1) == "x", "short limit", "n/a");
        var longText = BbCode.ToPlainText(new string('q', 500), 40);
        Check(longText.Length == 41 && longText.EndsWith("…", StringComparison.Ordinal), "preview truncated with ellipsis", longText.Length.ToString());
        Check(BbCode.ToPlainText("[list][*]one[*]two[/list]").Contains("one", StringComparison.Ordinal), "list flattens to text", BbCode.ToPlainText("[list][*]one[*]two[/list]"));
        Check(BbCode.ToPlainText("tab\there").Contains("here", StringComparison.Ordinal), "tabs collapsed", BbCode.ToPlainText("tab\there"));
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- labels

    private static void FormatTests()
    {
        Console.WriteLine("== labels ==");
        Check(Format.Score(3) == "+3" && Format.Score(0) == "0" && Format.Score(-2) == "-2", "score labels", Format.Score(3) + "/" + Format.Score(0) + "/" + Format.Score(-2));
        Check(Format.Posts(0) == "no comments" && Format.Posts(1) == "1 comment" && Format.Posts(7) == "7 comments", "post labels", "n/a");
        Check(Format.Status("needinfo") == "Needs info", "needinfo spelled out", Format.Status("needinfo"));
        Check(Format.Status("retest") == "Retest" && Format.Status("closed") == "Closed", "other statuses", Format.Status("retest") + "/" + Format.Status("closed"));
        Check(Format.Status("WEIRD") == "Weird", "unknown status is normalised", Format.Status("WEIRD"));
        Check(Format.Status("new_thing") == "New_thing", "unknown status capitalised", Format.Status("new_thing"));
        Check(Format.Status(null) == "unknown", "missing status", Format.Status(null));
        Check(Format.Status("") == "unknown", "blank status", Format.Status(""));
        Check(Format.Date(null) == string.Empty, "missing date", "n/a");
        Check(Format.DateTime(new DateTime(2026, 9, 14, 16, 8, 22)) == "2026-09-14 16:08", "date time label", Format.DateTime(new DateTime(2026, 9, 14, 16, 8, 22)));
        Check(Format.Title("  padded  ") == "padded", "title trimmed", Format.Title("  padded  "));
        Check(Format.Title(null) == "(no title)", "missing title", Format.Title(null));
        Check(Format.Tags(null) == "no tags", "missing tags", Format.Tags(null));
        Check(Format.Tags(new List<BugTag>()) == "no tags", "empty tag list", Format.Tags(new List<BugTag>()));
        Check(Format.Tags(new List<BugTag> { new("App / FFB"), new("App / Website") }) == "App / FFB  ·  App / Website", "tags joined", Format.Tags(new List<BugTag> { new("App / FFB"), new("App / Website") }));
        Check(new BugTag("x") { Id = "1" }.ToString() == "x", "tag prints its label", new BugTag("x") { Id = "1" }.ToString());
        Check(Format.Tags(new List<BugTag> { new(" "), new("") }) == "no tags", "blank-only tags read as no tags", Format.Tags(new List<BugTag> { new(" "), new("") }));
        OpeningCommentTests();
        TagNoteTests();
        RobustJsonTests();
        BoardStripTests();
        Check(FumbblBugClient.BugPageUrl("46 92") == "https://fumbbl.com/p/bugs?id/46%2092" && FumbblBugClient.ImageUrl(784139) == "https://fumbbl.com/i/784139", "bug page url", FumbblBugClient.BugPageUrl("46 92"));
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- helpers

    private static string Shape(string bbcode) => DumpAll(BbCode.Parse(bbcode));

    /// <summary>Tag changes: alone they shrink to a line; alongside a comment they ride beneath it.</summary>
    private static void TagNoteTests()
    {
        var bare = new BugCommentViewModel("1", new BugComment { Author = "Rijssiej", Date = new DateTime(2026, 11, 21, 1, 29, 7), Comment = "", Note = "Added tags: App / FFB" }, false);
        Check(bare.IsNote && !bare.HasBody && !bare.HasSideNote, "a tag change with nothing written is a note line", string.Empty);
        Check(bare.NoteAction == "Rijssiej added tags: App / FFB" && bare.DateLabel == "2026-11-21 01:29", "a tag change reads as who did what, with the date apart", bare.NoteAction);

        var blank = new BugCommentViewModel("1", new BugComment { Comment = "  \n ", Note = "Added tags: Action / Blitz" }, false);
        Check(blank.IsNote, "whitespace-only text still counts as nothing written", string.Empty);

        var spoken = new BugCommentViewModel("1", new BugComment { Comment = "Do you have a link to the game?", Note = "Added tags: App / FFB" }, false);
        Check(!spoken.IsNote && spoken.HasBody && spoken.HasSideNote && spoken.Note == "Added tags: App / FFB", "a comment that also changed tags keeps its text and shows the change beneath", string.Empty);

        var pictured = new BugCommentViewModel("1", new BugComment { Comment = "", Images = new[] { 786286 }, Note = "Added tags: Skill / Hypnotic Gaze" }, false);
        Check(!pictured.IsNote && pictured.HasImages && pictured.HasSideNote, "pictures with a tag change are not shrunk away", string.Empty);

        var plain = new BugCommentViewModel("1", new BugComment { Comment = "I see it too." }, false);
        Check(!plain.IsNote && !plain.HasSideNote, "an ordinary comment has no note", string.Empty);
    }

    /// <summary>Which comment is the report itself, so it is shown once rather than twice.</summary>
    private static void OpeningCommentTests()
    {
        var note = new BugComment { Id = "1", Comment = "", Note = "Added tags: App / FFB" };
        var report = new BugComment { Id = "2", Comment = "Line one,\n[b]line two[/b] with a [url=https://x.test]link[/url] and enough words to pass eighty characters easily." };
        var reply = new BugComment { Id = "3", Comment = "I see it too." };
        var flat = "Line one, line two with a link and enough words to pass eighty characters easily.";
        var thread = new List<BugComment> { note, report, reply };

        Check(ReferenceEquals(MainViewModel.OpeningComment(thread, flat), report), "search's flattened, markup-free copy matches the opening comment", string.Empty);
        Check(ReferenceEquals(MainViewModel.OpeningComment(thread, flat + " An edit added later."), report), "a copy that drifts after the opening still matches", string.Empty);
        Check(ReferenceEquals(MainViewModel.OpeningComment(thread, null), report), "no search text: the opening comment is the report", string.Empty);
        Check(MainViewModel.OpeningComment(thread, "Something else entirely, describing a different problem altogether in other words.") is null, "a different text keeps the whole thread", string.Empty);
        Check(MainViewModel.OpeningComment(new List<BugComment> { reply }, "I see") is null, "a short text must match whole, not just begin the same", string.Empty);
        Check(ReferenceEquals(MainViewModel.OpeningComment(new List<BugComment> { reply }, "I see  it too."), reply), "a short text matching whole is the report", string.Empty);
        Check(MainViewModel.OpeningComment(new List<BugComment> { note }, flat) is null, "a thread of notes has no opening comment", string.Empty);
    }

    /// <summary>Shapes the live API has not sent yet but nothing stops it sending: none may sink a whole reply.</summary>
    private static void RobustJsonTests()
    {
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var big = System.Text.Json.JsonSerializer.Deserialize<BugSummary>("""{"id":"1","score":99999999999,"numPosts":2.5,"newPosts":{"x":1},"lastPost":[1,2]}""", options)!;
        Check(big.Score == int.MaxValue && big.NumPosts == 2 && big.NewPosts == 0 && big.LastPost == 0, "lenient ints clamp, truncate and skip", $"{big.Score}/{big.NumPosts}/{big.NewPosts}/{big.LastPost}");

        var tags = System.Text.Json.JsonSerializer.Deserialize<BugSummary>("""{"id":"1","tags":[null,["App / FFB",{"a":[1]},12345678901],["Skill / Dodge",null,"7"]]}""", options)!;
        Check(tags.Tags is { Count: 2 } && tags.Tags[0].Label == "App / FFB" && tags.Tags[0].Id == "12345678901" && tags.Tags[1].Id == "7",
            "null tags dropped, nested slot skipped, big id kept", string.Join("|", tags.Tags?.Select(t => t.Label + "#" + t.Id) ?? Array.Empty<string>()));
        Check(AppTagButtonViewModel.HasAppTag(tags), "app tag found past a null entry", "n/a");
    }

    /// <summary>The board scroll the window asks for when a card opens the pane.</summary>
    private static void BoardStripTests()
    {
        // 1200 wide, pane 700 → strip ends at 500; inset 16, gap 12, column 300.
        Check(BugManager.Helpers.BoardStrip.OffsetToReveal(0, 16, 300, 1200, 700, 16) == 0, "strip: visible column stays put", "n/a");
        Check(BugManager.Helpers.BoardStrip.OffsetToReveal(0, 328, 300, 1200, 700, 16) == 140, "strip: hidden column scrolls just enough", BugManager.Helpers.BoardStrip.OffsetToReveal(0, 328, 300, 1200, 700, 16).ToString());
        Check(BugManager.Helpers.BoardStrip.OffsetToReveal(400, -100, 300, 1200, 700, 16) == 284, "strip: column off the left scrolls back", BugManager.Helpers.BoardStrip.OffsetToReveal(400, -100, 300, 1200, 700, 16).ToString());
        Check(BugManager.Helpers.BoardStrip.OffsetToReveal(0, 16, 300, 600, 400, 16) == 0, "strip: too narrow goes to left edge, never below zero", "n/a");
    }

    private static void CheckDump(string bbcode, string expected, string label) =>
        Check(Shape(bbcode) == expected, "parse: " + label, "want " + expected + " | got " + Shape(bbcode));

    private static string? Arg(string bbcode) => BbCode.Parse(bbcode).FirstOrDefault()?.Argument;

    private static double? Scale(string bbcode) => BbCode.Parse(bbcode).FirstOrDefault()?.Scale;

    private static bool Block(string bbcode) => BbCode.Parse(bbcode).FirstOrDefault()?.IsBlock ?? false;

    private static string DumpAll(IReadOnlyList<BbNode> nodes) => string.Join(",", nodes.Select(Dump));

    private static string Dump(BbNode node) => node.Kind switch
    {
        BbNodeKind.Text => "Text(" + node.Argument + ")",
        BbNodeKind.Image => "Image(" + node.Argument + ")",
        _ => node.Kind + "[" + DumpAll(node.Children) + "]",
    };

    private static void Check(bool condition, string label, string detail)
    {
        _checks++;
        if (!condition)
        {
            _failures++;
            Console.WriteLine("  FAIL  " + label + "   [" + Snip(detail) + "]");
        }
    }

    private static void CheckThrows(Func<Task> action, string label, string? messageContains)
    {
        _checks++;
        try
        {
            action().GetAwaiter().GetResult();
            _failures++;
            Console.WriteLine("  FAIL  " + label + "   [no exception thrown]");
        }
        catch (FumbblApiException ex)
        {
            if (messageContains is not null && !ex.Message.Contains(messageContains, StringComparison.Ordinal))
            {
                _failures++;
                Console.WriteLine("  FAIL  " + label + "   [message was: " + Snip(ex.Message) + "]");
            }
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine("  FAIL  " + label + "   [wrong exception: " + ex.GetType().Name + " " + Snip(ex.Message) + "]");
        }
    }

    /// <summary>For code running on the UI thread, where blocking on the task would deadlock: expects a <see cref="TranslationException"/>.</summary>
    private static async Task CheckThrowsAsync(Func<Task> action, string label, string messageContains)
    {
        _checks++;
        try
        {
            await action();
            _failures++;
            Console.WriteLine("  FAIL  " + label + "   [no exception thrown]");
        }
        catch (TranslationException ex)
        {
            if (!ex.Message.Contains(messageContains, StringComparison.Ordinal))
            {
                _failures++;
                Console.WriteLine("  FAIL  " + label + "   [message was: " + Snip(ex.Message) + "]");
            }
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine("  FAIL  " + label + "   [wrong exception: " + ex.GetType().Name + " " + Snip(ex.Message) + "]");
        }
    }

    /// <summary>Blocking wait for the sync test section; the harness is single-threaded there.</summary>
    private static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static string Decoded(string formBody) =>
        Uri.UnescapeDataString(formBody["tag=".Length..].Replace('+', ' '));

    private static async Task WaitUntil(Func<bool> condition, string label)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Check(condition(), label + " (within 5s)", string.Empty);
    }

    private static string Snip(string text)
    {
        text = text.Replace('\n', ' ').Replace('\r', ' ');
        return text.Length <= 90 ? text : text[..90] + "…";
    }

    /// <summary>Fixture folder, found by walking up from wherever the assembly happens to run.</summary>
    private static readonly string FixtureDir = FindFixtureDir();

    private static string FindFixtureDir()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = start; dir is not null; dir = Directory.GetParent(dir)?.FullName)
            {
                var candidate = Path.Combine(dir, "fixtures");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return "fixtures";
    }

    private static string Read(string name) => File.ReadAllText(Path.Combine(FixtureDir, name));

    private static async Task ServeAsync(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            _ = HandleAsync(context);
        }
    }

    private static async Task HandleAsync(HttpListenerContext context)
    {
        var path = context.Request.Url!.AbsolutePath;
        _lastMethod = context.Request.HttpMethod;
        if (path.StartsWith("/api/bug/comments/", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _commentReads);
        }
        // This request's own copy: _lastBody is shared, and background requests (poster reading)
        // overwrite it while this one is still being answered.
        string requestBody;
        using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
        {
            requestBody = await reader.ReadToEndAsync();
        }

        _lastBody = requestBody;

        var authorization = context.Request.Headers["Authorization"];
        if (path.StartsWith("/api/bug/", StringComparison.Ordinal))
        {
            _lastAuthorization = authorization;
        }

        string body;
        var threadId = path.StartsWith("/api/bug/comments/", StringComparison.Ordinal) ? path["/api/bug/comments/".Length..] : null;
        if (threadId is not null && _threads.TryGetValue(threadId, out var thread))
        {
            body = thread;
        }
        else
        switch (path)
        {
            // FUMBBL's shape: Basic id:secret plus grant_type, and errors as HTTP 200 objects.
            case "/api/oauth/token":
                var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(TestClientId + ":" + TestClientSecret));
                _lastTokenBody = requestBody;
                if (!requestBody.Contains("grant_type=client_credentials", StringComparison.Ordinal))
                {
                    body = """{"error":"Unknown grant type"}""";
                }
                else if (authorization != expected || _lastMethod != "POST")
                {
                    body = """{"error":"Authorization failed"}""";
                }
                else
                {
                    body = "{\"access_token\":\"tok-" + Interlocked.Increment(ref _tokensIssued) + "\",\"token_type\":\"Bearer\",\"expires_in\":3600}";
                }

                break;
            case "/api/oauth/identity":
                body = authorization is { } bearer && bearer.StartsWith("Bearer tok-", StringComparison.Ordinal) && bearer != "Bearer " + _rejectedToken ? "16154" : "0";
                break;
            case "/api/coach/get/16154":
                body = """{"id":16154,"name":"TestCoach","rating":"Rookie"}""";
                break;
            case "/api/image/upload":
                lock (_uploads)
                {
                    _uploads.Add((context.Request.ContentType ?? string.Empty, requestBody, authorization));
                }

                body = authorization is null || !authorization.StartsWith("Bearer tok-", StringComparison.Ordinal)
                    ? """{"error":"Not logged in"}"""
                    : _uploadMode switch
                    {
                        "error" => "\"Error:3 That isn't a picture.\"",
                        "html" => "<html>nope</html>",
                        _ => Interlocked.Increment(ref _uploadIds).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    };
                break;
            case var write when write.StartsWith("/api/bug/setstatus/", StringComparison.Ordinal) || write.StartsWith("/api/bug/postcomment/", StringComparison.Ordinal):
                lock (_writes)
                {
                    _writes.Add((path, requestBody, authorization));
                }

                var writeId = path.Split('/')[4];
                body = authorization is null || !authorization.StartsWith("Bearer tok-", StringComparison.Ordinal)
                    ? """{"error":"Not logged in"}"""
                    : _writeMode == "error" || _failWritesFor.ContainsKey(writeId)
                        ? "\"Error:7 You may not change this report.\""
                        : path.StartsWith("/api/bug/postcomment/", StringComparison.Ordinal) ? "4692" : string.Empty;
                if (_echoComments && body == "4692")
                {
                    var comment = System.Web.HttpUtility.ParseQueryString(requestBody)["comment"] ?? string.Empty;
                    if (comment.Length > 0)
                    {
                        _posted.GetOrAdd(writeId, _ => new List<string>()).Add(comment);
                    }
                }
                break;
            case "/api/bug/tags" when _rejectedToken is not null && authorization == "Bearer " + _rejectedToken:
            case "/api/bug/search" when _rejectedToken is not null && authorization == "Bearer " + _rejectedToken:
                context.Response.StatusCode = 401;
                body = string.Empty;
                break;
            case "/api/bug/tags":
                // Served slowly so the board's starting axis is decided while the vocabulary is missing.
                if (_tagsMode == "slow")
                {
                    await Task.Delay(500);
                }

                body = _tagsMode == "error" ? Read("error.txt") : Read("tags.json");
                break;
            case "/api/bug/search":
                // Slow, and the two-tag pair: so a category can be chosen after the vocabulary and
                // before the reports.
                if (_searchMode == "slow")
                {
                    await Task.Delay(500);
                }

                body = _searchMode switch
                {
                    "error" => Read("error.txt"),
                    "html" => Read("html.txt"),
                    "malformed" => Read("malformed.txt"),
                    "pair" => Read("search-pair.json"),
                    "slow" => Read("search-pair.json"),
                    "status" => Read("search-status.json"),
                    "none" => "[]",
                    _ => Read("search.json"),
                };
                break;
            case "/api/bug/comments/999":
                body = string.Empty;
                break;
            // A server failure with nothing in the body: must not read as an empty thread.
            case "/api/bug/comments/500":
                context.Response.StatusCode = 500;
                body = string.Empty;
                break;
            case "/api/bug/comments/888":
                body = Read("malformed.txt");
                break;
            // Served slowly so the view model's staleness guard has something to reject.
            case "/api/bug/comments/4490":
                await Task.Delay(500);
                body = Read("comments-slow.json");
                break;
            case "/api/bug/comments/4692":
                body = Read("comments.json");
                break;
            // The same replayed thread for the report the status board opens, so that check is about
            // the board rather than about a missing fixture.
            case "/api/bug/comments/4801":
                body = Read("comments.json");
                break;
            // A thread linking to two other reports (one on the board, one not) and to itself.
            case "/api/bug/comments/4739":
                body = """[{"id":"1","date":"2026-12-04 13:37:16","author":"Linker","authorId":"5","images":[],"comment":"Same as https://fumbbl.com/p/bugs?id/4692 and [url=/p/bugs?id=9001]this closed one[/url]. Also https://fumbbl.com/p/bugs?id/4739 (itself).","note":null}]""";
                break;
            // A thread with an entry that has nothing in it, which the pane leaves out.
            case "/api/bug/comments/4738":
                body = """[{"id":"1","date":"2026-12-04 06:33:53","author":"Reporter","authorId":"1","images":[],"comment":"Expected: trickster before hypno","note":null},{"id":"2","date":"2026-12-04 07:00:00","author":"Candlejack","authorId":"2","images":[],"comment":"","note":null},{"id":"3","date":"2026-12-04 08:00:00","author":"Helper","authorId":"3","images":[],"comment":"Hallo, das ist ein Fehler.","note":null}]""";
                break;
            case "/api/llm/chat/completions":
                Interlocked.Increment(ref _llmRequests);
                _lastLlmBody = requestBody;
                _lastLlmAuth = authorization;
                if (_llmMode == "error")
                {
                    context.Response.StatusCode = 401;
                    body = """{"error":{"message":"Incorrect API key provided.","type":"invalid_request_error"}}""";
                    break;
                }

                if (_llmMode == "empty")
                {
                    body = """{"choices":[]}""";
                    break;
                }

                {
                    using var request = System.Text.Json.JsonDocument.Parse(requestBody);
                    var text = request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
                    var reply = text.StartsWith("English:", StringComparison.Ordinal)
                        ? TranslationService.AlreadyEnglishMarker
                        : "<think>\nThe user wants English.\n</think>\n[b]EN[/b] " + text;
                    body = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = reply } } } });
                }

                break;
            case "/api/bug/comments/1":
                body = "[]";
                break;
            case "/api/bug/details/888":
                body = Read("html.txt");
                break;
            default:
                body = path.StartsWith("/api/bug/details/", StringComparison.Ordinal) ? Read("details.json") : Read("error.txt");
                break;
        }

        // Comments posted while echoing join the thread they were posted to, newest last.
        if (threadId is not null && _echoComments && _posted.TryGetValue(threadId, out var posted) && body.TrimStart().StartsWith('['))
        {
            var entries = System.Text.Json.Nodes.JsonNode.Parse(body)!.AsArray();
            var n = 0;
            foreach (var text in posted.ToList())
            {
                entries.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["id"] = "echo" + ++n,
                    ["date"] = DateTime.Now.AddMinutes(n).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                    ["author"] = "Tester",
                    ["authorId"] = "77",
                    ["images"] = new System.Text.Json.Nodes.JsonArray(),
                    ["comment"] = text,
                    ["note"] = null,
                });
            }

            body = entries.ToJsonString();
        }

        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}
