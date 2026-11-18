using Simple2.Contracts;

namespace Simple2.Client.Api;

// In-memory view/draft state only. The server is the sole transcript store.
public sealed class ChatState : IDisposable
{
    private readonly Simple2Api api;
    private readonly SessionState session;
    private readonly Dictionary<Guid, DraftState> drafts = [];
    private readonly List<ConversationDto> conversations = [];
    private readonly List<MessageDto> messages = [];
    private CancellationTokenSource viewCancellation = new();
    private long viewVersion;
    private bool active, listReloadRequested;
    private Guid? routeId;
    private int listOffset;
    private DraftState CurrentDraft => GetDraft(routeId);
    public IReadOnlyList<ConversationDto> Conversations => conversations;
    public IReadOnlyList<MessageDto> Messages => messages;
    public ConversationDto? Conversation { get; private set; }
    public int ConversationTotal { get; private set; }
    public bool LoadingList { get; private set; }
    public bool LoadingMessages { get; private set; }
    public bool LoadingEarlier { get; private set; }
    public bool Sending { get; private set; }
    public bool CheckingSaved { get; private set; }
    public bool Deleting { get; private set; }
    public bool HasEarlier => NextBeforeSequence is not null;
    public int? NextBeforeSequence { get; private set; }
    public bool HasMoreConversations => listOffset < ConversationTotal;
    public bool RequiresReload { get; private set; }
    public bool NotFound { get; private set; }
    public Guid? DeleteTarget { get; set; }
    public ApiException? ListError { get; private set; }
    public ApiException? MessageError { get; private set; }
    public ApiException? SendError { get; private set; }
    public string? Notice { get; private set; }
    public PendingQuestion? Pending => CurrentDraft.Pending;
    public string Draft
    {
        get => CurrentDraft.Text;
        set { if (!Sending && Pending is null) CurrentDraft.Text = value; }
    }
    public event Action? Changed;
    public event Action<string, bool>? NavigateRequested;

    public ChatState(Simple2Api api, SessionState session)
    {
        this.api = api;
        this.session = session;
        session.PrivateStateCleared += ClearPrivate;
    }

    public bool IsRoute(Guid? id) => active && routeId == id;

    public async Task OpenAsync(Guid? id)
    {
        if (!session.CanChat || IsRoute(id)) return;
        EndView();
        active = true;
        routeId = id;
        var ticket = Capture();
        LoadingMessages = id is not null;
        Notify();
        await Task.WhenAll(LoadConversationsAsync(true), id is { } value ? LoadLatestAsync(value, ticket, true) : Task.CompletedTask);
    }

    public async Task LoadConversationsAsync(bool reset = false)
    {
        if (!active || ListError?.IsCoolingDown == true) return;
        if (LoadingList) { if (reset) listReloadRequested = true; return; }
        var ticket = Capture();
        LoadingList = true;
        ListError = null;
        Notify();
        try
        {
            var page = await api.ConversationsAsync(reset ? 0 : listOffset, ticket.Token);
            if (!Current(ticket) || listReloadRequested) return;
            if (reset) conversations.Clear();
            foreach (var item in page.Items)
            {
                conversations.RemoveAll(x => x.Id == item.Id);
                conversations.Add(item);
            }
            conversations.Sort((a, b) => { var date = b.UpdatedAt.CompareTo(a.UpdatedAt); return date != 0 ? date : a.Id.CompareTo(b.Id); });
            ConversationTotal = page.Total;
            listOffset = page.Offset + page.Items.Count;
        }
        catch (ApiException error) { if (Current(ticket)) ListError = error; }
        catch (OperationCanceledException) when (!Current(ticket)) { }
        finally
        {
            if (Current(ticket))
            {
                LoadingList = false;
                var reload = listReloadRequested;
                listReloadRequested = false;
                Notify();
                if (reload) await LoadConversationsAsync(true);
            }
        }
    }

    public async Task ReloadAsync()
    {
        if (routeId is not { } id || LoadingMessages || Sending || CheckingSaved || MessageError?.IsCoolingDown == true) return;
        var ticket = Capture();
        await LoadLatestAsync(id, ticket, false);
    }

    private async Task LoadLatestAsync(Guid id, ViewTicket ticket, bool replace)
    {
        if (!Current(ticket)) return;
        LoadingMessages = true;
        MessageError = null;
        Notify();
        try
        {
            var page = await api.MessagesAsync(id, ct: ticket.Token);
            if (!Current(ticket) || routeId != id) return;
            var hadEarlier = !replace && messages.Count > 0 && page.Items.Count > 0 && messages[0].Sequence < page.Items[0].Sequence;
            if (replace) messages.Clear();
            MergePage(page);
            if (!hadEarlier) NextBeforeSequence = page.HasMore ? page.NextBeforeSequence : null;
            RequiresReload = false;
            NotFound = false;
            ReconcileLoaded();
        }
        catch (ApiException error)
        {
            if (!Current(ticket)) return;
            MessageError = error.StatusCode == 404
                ? new ApiException("Conversation not found or unavailable.", "not_found", 404) : error;
            RequiresReload = true;
            NotFound = error.StatusCode == 404;
            if (NotFound) { messages.Clear(); Conversation = null; }
        }
        catch (OperationCanceledException) when (!Current(ticket)) { }
        finally { if (Current(ticket)) { LoadingMessages = false; Notify(); } }
    }

    public async Task LoadEarlierAsync()
    {
        if (routeId is not { } id || NextBeforeSequence is not { } before || LoadingEarlier || LoadingMessages || Sending || CheckingSaved || MessageError?.IsCoolingDown == true) return;
        var ticket = Capture();
        LoadingEarlier = true;
        MessageError = null;
        Notify();
        try
        {
            var page = await api.MessagesAsync(id, before, ticket.Token);
            if (!Current(ticket)) return;
            if (Conversation is { } current && page.Conversation.Version > current.Version) RequiresReload = true;
            MergePage(page); // Older metadata must never regress the current version.
            NextBeforeSequence = page.HasMore ? page.NextBeforeSequence : null;
            ReconcileLoaded();
        }
        catch (ApiException error) { if (Current(ticket)) MessageError = error; }
        catch (OperationCanceledException) when (!Current(ticket)) { }
        finally { if (Current(ticket)) { LoadingEarlier = false; Notify(); } }
    }

    public async Task SendAsync()
    {
        if (!active || !session.CanChat || Sending || CheckingSaved || LoadingMessages || LoadingEarlier || NotFound ||
            SendError?.IsCoolingDown == true || Pending?.Conflict == true || RequiresReload && Pending is null) return;
        var draft = CurrentDraft;
        var question = draft.Pending?.Message ?? draft.Text.Trim();
        if (string.IsNullOrWhiteSpace(question) || question.Length > PublicLimits.MaximumQuestionCharacters)
        {
            SendError = ApiException.Validation("message", $"Enter a question from 1 to {PublicLimits.MaximumQuestionCharacters:N0} characters.");
            Notify();
            return;
        }
        var ticket = Capture();
        Sending = true;
        SendError = null;
        Notice = null;
        var sent = false;
        Notify();
        try
        {
            if (Conversation is null)
            {
                var created = await api.CreateConversationAsync(ticket.Token);
                if (!Current(ticket)) return;
                Conversation = created;
                if (LoadingList) listReloadRequested = true;
                drafts.Remove(Guid.Empty);
                drafts[created.Id] = draft;
                routeId = created.Id; // Adopt this route before navigation reruns the page lifecycle.
                conversations.Insert(0, created);
                ConversationTotal++;
                listOffset++;
                NavigateRequested?.Invoke($"/chat/{created.Id:D}", true);
            }
            var pending = draft.Pending ??= new PendingQuestion(Guid.NewGuid(), question, Conversation.Version);
            pending.Uncertain = true; // A cancelled/lost response must keep this exact logical request.
            sent = true;
            var exchange = await api.SendMessageAsync(Conversation.Id,
                new SendMessageRequest(pending.Message, pending.ClientRequestId, pending.ExpectedVersion), ticket.Token);
            if (!Current(ticket)) return;
            if (exchange.ConversationId != Conversation.Id || exchange.UserMessage.ClientRequestId != pending.ClientRequestId ||
                exchange.AssistantMessage.ClientRequestId != pending.ClientRequestId)
                throw new ApiException("The saved response could not be reconciled. Check saved messages before retrying.", "invalid_response", mayHaveCommitted: true);
            MergeMessages([exchange.UserMessage, exchange.AssistantMessage]);
            Conversation = Conversation with { Version = Math.Max(Conversation.Version, exchange.Version) };
            draft.Text = "";
            draft.Pending = null;
            Notice = "Answer saved.";
            RequiresReload = true;
            Notify();
            // Replays can return an OLD exchange version. Always rediscover current metadata before another send.
            await LoadLatestAsync(Conversation.Id, ticket, false);
            if (Current(ticket)) await LoadConversationsAsync(true);
        }
        catch (ApiException error)
        {
            if (!Current(ticket)) return;
            SendError = error;
            if (!sent) draft.Pending = null;
            else if (error.Code == "conversation_changed")
            {
                draft.Pending = null;
                RequiresReload = true;
                await LoadLatestAsync(routeId!.Value, ticket, false);
                Notice = "This conversation changed. Review the saved messages, then send your preserved draft when ready.";
            }
            else if (error.Code == "request_id_conflict" && draft.Pending is { } conflict)
            {
                conflict.Conflict = true;
                await ReconcileAsync(ticket);
            }
            else if (error.Code == "conversation_busy" && draft.Pending is { } busy)
                busy.Uncertain = false;
            else if (!error.MayHaveCommitted)
                draft.Pending = null; // Definite pre-commit failure: the draft remains editable.
        }
        catch (OperationCanceledException) when (!Current(ticket)) { /* Draft/request ID survive route changes, not account changes. */ }
        finally { if (Current(ticket)) { Sending = false; Notify(); } }
    }

    public async Task CheckSavedAsync()
    {
        if (!active || routeId is null || Sending || CheckingSaved || SendError?.IsCoolingDown == true) return;
        await ReconcileAsync(Capture());
    }

    private async Task ReconcileAsync(ViewTicket ticket)
    {
        if (routeId is not { } id) return;
        CheckingSaved = true;
        Notify();
        try
        {
            var page = await api.MessagesAsync(id, ct: ticket.Token);
            if (!Current(ticket)) return;
            MergePage(page);
            RequiresReload = false;
            NextBeforeSequence = page.HasMore ? page.NextBeforeSequence : null;
            while (!ReconcileLoaded() && page.HasMore && page.NextBeforeSequence is { } before)
            {
                page = await api.MessagesAsync(id, before, ticket.Token);
                if (!Current(ticket)) return;
                MergePage(page);
                NextBeforeSequence = page.HasMore ? page.NextBeforeSequence : null;
            }
            if (Pending is not null)
                Notice = Pending.Conflict
                    ? "Review the conflicting saved exchange below before releasing this draft as a new question."
                    : "No saved exchange for this request was found yet. Retry the same question and request ID; a running send may still finish.";
            MessageError = null;
        }
        catch (ApiException error) { if (Current(ticket)) { MessageError = error; RequiresReload = true; } }
        catch (OperationCanceledException) when (!Current(ticket)) { }
        finally { if (Current(ticket)) { CheckingSaved = false; Notify(); } }
    }

    private bool ReconcileLoaded()
    {
        if (Pending is not { } pending) return true;
        var pair = messages.Where(x => x.ClientRequestId == pending.ClientRequestId).ToArray();
        var user = pair.FirstOrDefault(x => x.Role == MessageRole.User);
        var assistant = pair.FirstOrDefault(x => x.Role == MessageRole.Assistant);
        if (user is null || assistant is null) return false;
        if (user.Content == pending.Message)
        {
            CurrentDraft.Pending = null;
            CurrentDraft.Text = "";
            SendError = null;
            Notice = "The answer was already saved. No duplicate question was sent.";
        }
        else { pending.Conflict = true; pending.ConflictReviewed = true; }
        return true;
    }

    public void ReleaseConflictedDraft()
    {
        if (Sending || Pending is not { Conflict: true, ConflictReviewed: true }) return;
        CurrentDraft.Pending = null;
        SendError = null;
        Notice = "Your draft is now a new question. Review it and choose Send when ready.";
        Notify();
    }

    public async Task DeleteConversationAsync(Guid id)
    {
        if (!active || Sending || Deleting || ListError?.IsCoolingDown == true) return;
        var ticket = Capture();
        Deleting = true;
        ListError = null;
        Notify();
        try
        {
            await api.DeleteConversationAsync(id, ticket.Token);
            if (!Current(ticket)) return;
            drafts.Remove(id);
            DeleteTarget = null;
            if (routeId == id) NavigateRequested?.Invoke("/chat", false);
            else await LoadConversationsAsync(true);
        }
        catch (ApiException error) { if (Current(ticket)) ListError = error; }
        catch (OperationCanceledException) when (!Current(ticket)) { }
        finally { if (Current(ticket)) { Deleting = false; Notify(); } }
    }

    private void MergePage(MessagePageDto page)
    {
        if (Conversation is null || page.Conversation.Version >= Conversation.Version) Conversation = page.Conversation;
        MergeMessages(page.Items);
    }
    private void MergeMessages(IEnumerable<MessageDto> items)
    {
        var merged = messages.Concat(items).GroupBy(x => x.Id).Select(x => x.Last())
            .GroupBy(x => x.Sequence).Select(x => x.Last()).OrderBy(x => x.Sequence).ToArray();
        messages.Clear();
        messages.AddRange(merged);
    }
    private DraftState GetDraft(Guid? id)
    {
        var key = id ?? Guid.Empty;
        if (!drafts.TryGetValue(key, out var draft)) drafts[key] = draft = new();
        return draft;
    }
    private ViewTicket Capture() => new(viewVersion, viewCancellation.Token);
    private bool Current(ViewTicket ticket) => active && ticket.Version == viewVersion && !ticket.Token.IsCancellationRequested && session.CanChat;
    private void Notify() => Changed?.Invoke();
    public void Deactivate() { EndView(); Notify(); }
    private void EndView()
    {
        active = false;
        viewVersion++;
        viewCancellation.Cancel();
        viewCancellation.Dispose();
        viewCancellation = new();
        conversations.Clear();
        messages.Clear();
        Conversation = null;
        routeId = null;
        listOffset = ConversationTotal = 0;
        listReloadRequested = false;
        LoadingList = LoadingMessages = LoadingEarlier = Sending = CheckingSaved = Deleting = RequiresReload = NotFound = false;
        NextBeforeSequence = null;
        DeleteTarget = null;
        ListError = MessageError = SendError = null;
        Notice = null;
    }
    private void ClearPrivate() { EndView(); drafts.Clear(); Notify(); }
    public void Dispose()
    {
        session.PrivateStateCleared -= ClearPrivate;
        EndView();
        viewCancellation.Dispose();
        drafts.Clear();
    }
    private sealed class DraftState
    {
        public string Text { get; set; } = "";
        public PendingQuestion? Pending { get; set; }
    }
    private readonly record struct ViewTicket(long Version, CancellationToken Token);
}

public sealed class PendingQuestion(Guid clientRequestId, string message, int expectedVersion)
{
    public Guid ClientRequestId { get; } = clientRequestId;
    public string Message { get; } = message;
    public int ExpectedVersion { get; } = expectedVersion;
    public bool Uncertain { get; set; }
    public bool Conflict { get; set; }
    public bool ConflictReviewed { get; set; }
}
