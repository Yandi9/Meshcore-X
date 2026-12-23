using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Data;
using MC1.Core.Mcoimg;
using MC1.Core.Meshseq;
using MC1.Core.Services;
using MC1.Core.Utilities;
using MC1.Windows.Services;

namespace MC1.Windows.ViewModels;

/// <summary>A message found by a search, as shown in a list.</summary>
public sealed record MessageHitItem(MessageSearchHit Hit, string Sender, string Snippet, string TimeText, MessageSearchQuery Query)
{
    public string ChatTitle => Hit.ConversationTitle;

    public static MessageHitItem From(MessageSearchHit hit, MessageSearchQuery query)
    {
        var text = hit.Text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        // Start near the first match so it can be seen.
        var first = query.Highlights(text) is { Count: > 0 } marks ? marks[0].Start : 0;
        if (first > 36)
        {
            var cut = text.IndexOf(' ', first - 30);
            text = "…" + text[(cut >= 0 && cut < first ? cut + 1 : first)..];
        }
        if (text.Length > 160) text = text[..160] + "…";
        return new(hit, hit.IsOutgoing ? L.T("You") : hit.SenderName ?? hit.ConversationTitle, text,
            Formatters.RelativeTime(DateTimeOffset.FromUnixTimeMilliseconds(hit.SortDate)), query);
    }
}

// Pictures and tunes, quick messages, and search.
public sealed partial class ConversationViewModel
{
    // MARK: Pictures and tunes in the message box

    /// <summary>The picture or tune that was pasted (or drawn); null for ordinary text.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRich), nameof(RichPicture), nameof(RichTitle), nameof(RichBudget), nameof(RichProblem), nameof(HasRichProblem))]
    private RichDraft? _rich;
    [ObservableProperty] private TuneItemViewModel? _richTune;

    public bool IsRich => Rich is not null;
    public McoImageContent? RichPicture => Rich?.Picture is { IsPicture: true } p ? p : null;
    public string RichTitle => Rich is { IsTune: true } ? L.T("meshseq tune") : L.T("Image");
    public string RichBudget => Rich is { MaxBytes: > 0 } r ? L.F("{0} of {1} bytes", r.Bytes, r.MaxBytes) : "";
    public string RichProblem => Rich is null ? "" : MessageService.DraftProblem(Rich);
    public bool HasRichProblem => RichProblem.Length > 0;

    private void UpdateRich()
    {
        var text = Draft ?? "";
        var rich = Kind == ConversationKind.Channel ? Core.Messages.ChannelDraft(text) : RichDraft.ForText(text, MaxBytes);
        if (rich?.Tune?.CanonicalText != Rich?.Tune?.CanonicalText)
        {
            RichTune?.StopIfPlaying();
            RichTune = rich?.Tune is { } tune ? new TuneItemViewModel("draft/" + Key, SeqCodec.DecodeSong(tune.CanonicalText), tune) : null;
        }
        Rich = rich;
    }

    [RelayCommand]
    private void ClearRich()
    {
        Draft = "";
        FocusComposerRequested?.Invoke();
    }

    /// <summary>What was drawn in this chat and not sent yet.</summary>
    private readonly PixelDraft _drawing = new();

    [RelayCommand]
    private async Task DrawPicture() =>
        await AppHost.Dialogs.ShowDialog(new PixelPaintViewModel(this, _drawing), L.T("Pixel Paint"), 460, 690);

    /// <summary>Channel pictures travel as data when the radio can; everything else is text.</summary>
    internal bool SendsPicturesAsData => Kind == ConversationKind.Channel && Core.Capabilities?.SupportsChannelData == true;

    internal RichDraft? MeasurePicture(string text) => Kind == ConversationKind.Channel ? Core.Messages.ChannelDraft(text) : RichDraft.ForText(text, MaxBytes);

    /// <summary>Queues a message; the message box is left alone.</summary>
    internal void Post(string text, string? replyTo = null)
    {
        switch (Kind)
        {
            case ConversationKind.Direct: Core.Messages.QueueDirectMessage(Contact!, text, replyTo); break;
            case ConversationKind.Channel: Core.Messages.QueueChannelMessage(Channel!.Idx, text); break;
            case ConversationKind.Room: Core.Rooms.Post(Room!, text); break;
        }
        ClearDivider();
        ReleaseUnreadHold();
        if (IsHistory) JumpToLatest();
        // It's saved already: show it right away rather than after the change notification's short delay.
        else LoadMessages();
    }

    // MARK: Quick replies and messages

    /// <summary>Puts a quick reply or message in the box, after what's there.</summary>
    public void InsertQuick(string text)
    {
        var draft = (Draft ?? "").TrimEnd();
        Draft = draft.Length == 0 ? text : draft + " " + text;
        FocusComposerRequested?.Invoke();
    }

    [RelayCommand]
    private static async Task ManageQuickReplies() => await AppHost.Dialogs.ShowDialog(new QuickRepliesViewModel(), L.T("Quick replies"), 620, 720);

    // MARK: Search in this chat

    private CancellationTokenSource? _searchRun;
    private Debouncer? _searchSoon;
    private IReadOnlyList<MessageSearchHit> _hits = [];
    private int _hitIndex = -1;
    private string? _startAt;

    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _searchStatus = "";
    [ObservableProperty] private bool _hasMatches;
    [ObservableProperty] private bool _showSearchResults;
    [ObservableProperty] private bool _canGoOlder;
    [ObservableProperty] private bool _canGoNewer;
    /// <summary>Marks the searched words in the messages.</summary>
    [ObservableProperty] private MessageSearchQuery? _activeQuery;
    public ObservableCollection<MessageHitItem> SearchResults { get; } = [];
    public string SearchPrompt => L.F("Search in {0}", Title);

    /// <summary>The view scrolls to this message.</summary>
    public event Action<string>? MessageFound;
    public event Action? FocusSearchRequested;

    [RelayCommand]
    public void OpenSearch()
    {
        OnPropertyChanged(nameof(SearchPrompt));
        IsSearching = true;
        FocusSearchRequested?.Invoke();
    }

    [RelayCommand]
    public void CloseSearch()
    {
        IsSearching = false;
        ShowSearchResults = false;
        SearchText = "";
        _searchRun?.Cancel();
        SetHits([], null);
        FocusComposerRequested?.Invoke();
    }

    /// <summary>Opened from the search over all chats: the same words here, at that message.</summary>
    public void SearchAt(string text, string messageId)
    {
        OnPropertyChanged(nameof(SearchPrompt));
        IsSearching = true;
        _startAt = messageId;
        if (SearchText != text) SearchText = text;
        _ = RunSearchAsync();
    }

    partial void OnSearchTextChanged(string value) => (_searchSoon ??= new Debouncer(TimeSpan.FromMilliseconds(220), () => _ = RunSearchAsync())).Trigger();

    private async Task RunSearchAsync()
    {
        if (!IsSearching) return;
        _searchRun?.Cancel();
        var run = _searchRun = new CancellationTokenSource();
        var query = new MessageSearchQuery(SearchText);
        var radio = Core.RadioId;
        if (query.IsEmpty || radio is null) { SetHits([], null); return; }
        try
        {
            var hits = await Task.Run(() => Core.Db.SearchConversation(radio, Key, query, ct: run.Token), run.Token);
            if (!run.IsCancellationRequested) SetHits(hits, query);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Core.Log.Warn("Search", ex.Message);
            if (!run.IsCancellationRequested) { SetHits([], null); SearchStatus = L.T("Search failed"); }
        }
    }

    private void SetHits(IReadOnlyList<MessageSearchHit> hits, MessageSearchQuery? query)
    {
        var at = _startAt ?? (_hitIndex >= 0 && _hitIndex < _hits.Count && query?.Words.SequenceEqual(ActiveQuery?.Words ?? []) == true ? _hits[_hitIndex].MessageId : null);
        _startAt = null;
        _hits = hits;
        ActiveQuery = query;
        HasMatches = hits.Count > 0;
        SearchResults.Clear();
        foreach (var h in hits.Take(200)) SearchResults.Add(MessageHitItem.From(h, query!));
        _hitIndex = -1;
        if (hits.Count == 0)
        {
            ShowSearchResults = false;
            SearchStatus = query is null ? "" : L.T("No matches");
            CanGoOlder = CanGoNewer = false;
            foreach (var m in Messages) m.IsFound = false;
            return;
        }
        var start = 0;
        if (at is not null)
            for (var i = 0; i < hits.Count; i++)
                if (hits[i].MessageId == at) { start = i; break; }
        GoTo(start);
    }

    private void GoTo(int index)
    {
        if (index < 0 || index >= _hits.Count) return;
        _hitIndex = index;
        SearchStatus = L.F("{0} of {1}", index + 1, _hits.Count);
        // Newest first in the list, so "older" goes down it.
        CanGoOlder = index < _hits.Count - 1;
        CanGoNewer = index > 0;
        if (!Reveal(_hits[index].MessageId)) SearchStatus = L.T("Message is no longer available");
    }

    [RelayCommand] private void OlderMatch() => GoTo(_hitIndex + 1);
    [RelayCommand] private void NewerMatch() => GoTo(_hitIndex - 1);
    [RelayCommand]
    private void ToggleSearchResults()
    {
        ShowSearchResults = !ShowSearchResults && HasMatches;
        // The list takes or gives back room: keep the found message in view.
        if (_hitIndex >= 0) MessageFound?.Invoke(_hits[_hitIndex].MessageId);
    }

    [RelayCommand]
    private void OpenHit(MessageHitItem item)
    {
        ShowSearchResults = false;
        for (var i = 0; i < _hits.Count; i++)
            if (_hits[i].MessageId == item.Hit.MessageId) { GoTo(i); return; }
    }

    // MARK: Older parts of the chat

    /// <summary>More messages than this before the found one: only the part around it is shown.</summary>
    private const int FarBack = 600;
    private string? _anchorId;
    private int _before, _after;

    /// <summary>An older part of the chat is shown; the newest messages are further on.</summary>
    [ObservableProperty] private bool _isHistory;

    /// <summary>Loads as much as needed to show a message and scrolls to it.</summary>
    private bool Reveal(string id)
    {
        if (Messages.All(m => m.Id != id))
        {
            var count = Core.RadioId is { } radio ? Core.Db.CountMessagesFrom(radio, Key, id) : 0;
            if (count == 0) return false;
            if (count <= FarBack) { _anchorId = null; _limit = Math.Max(_limit, count + 40); }
            else (_anchorId, _before, _after) = (id, 80, 120);
            Messages.Clear();
            LoadMessages();
            if (Messages.All(m => m.Id != id)) return false;
        }
        foreach (var m in Messages) m.IsFound = m.Id == id;
        MessageFound?.Invoke(id);
        return true;
    }

    /// <summary>The records to show: all that were loaded, or the part around the found message.</summary>
    private IReadOnlyList<T> Part<T>(IReadOnlyList<T> loaded, Func<T, string> id)
    {
        if (_anchorId is null) { IsHistory = false; return loaded; }
        var at = -1;
        for (var i = 0; i < loaded.Count; i++)
            if (id(loaded[i]) == _anchorId) { at = i; break; }
        if (at < 0) { _anchorId = null; IsHistory = false; return loaded.Skip(Math.Max(0, loaded.Count - PageSize)).ToList(); }
        var end = Math.Min(loaded.Count, at + _after);
        IsHistory = end < loaded.Count;
        if (!IsHistory) _anchorId = null;
        return loaded.Take(end).ToList();
    }

    [RelayCommand]
    private void LoadNewer()
    {
        _after += PageSize;
        LoadMessages();
    }

    [RelayCommand]
    public void JumpToLatest()
    {
        _anchorId = null;
        _limit = PageSize;
        Messages.Clear();
        LoadMessages();
        MessagesAppended?.Invoke(true);
    }
}
