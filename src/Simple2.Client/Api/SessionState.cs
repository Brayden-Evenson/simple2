using Simple2.Contracts;

namespace Simple2.Client.Api;

public sealed class SessionState : IDisposable
{
    private readonly Simple2Api api;
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private int transition;
    public SessionUserDto? User { get; private set; }
    public bool Initialized { get; private set; }
    public bool Discovering { get; private set; }
    public bool SigningOut { get; private set; }
    public bool PrivateViewSuspended { get; private set; }
    public bool AccessUncertain { get; private set; }
    public bool RecheckingAccess { get; private set; }
    public long PrivacyVersion { get; private set; }
    public ApiException? StartupError { get; private set; }
    public ApiException? SecurityError { get; private set; }
    public ApiException? LogoutError { get; private set; }
    public bool CanChat => Initialized && !PrivateViewSuspended && !AccessUncertain && !RecheckingAccess && User?.Access == AccessState.Active;
    public bool IsAdmin => CanChat && User?.Role == Role.Admin;
    public event Action? Changed;
    public event Action? PrivateStateCleared;

    public SessionState(Simple2Api api)
    {
        this.api = api;
        api.AccessFailure = HandleAccessFailureAsync;
    }

    public async Task InitializeAsync()
    {
        if (Discovering || Initialized || StartupError?.IsCoolingDown == true) return;
        Discovering = true;
        StartupError = null;
        Notify();
        try
        {
            await RefreshAsync();
            await api.EnsureCsrfAsync();
            Initialized = true;
        }
        catch (ApiException error) { StartupError = error; }
        finally { Discovering = false; Notify(); }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var current = transition;
        await refreshLock.WaitAsync(ct);
        try
        {
            var session = await api.MeAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (current == transition) Apply(session.User);
        }
        finally { refreshLock.Release(); }
    }

    public async Task SignInAsync(string email, string password, CancellationToken ct = default)
    {
        var session = await api.LoginAsync(new CredentialsRequest(email, password), ct);
        transition++;
        PrivateViewSuspended = false;
        LogoutError = null;
        Apply(session.User, clearPrivate: true);
        await RefreshSecurityTokenAsync(ct);
    }

    public async Task RefreshSecurityTokenAsync(CancellationToken ct = default)
    {
        SecurityError = null;
        try { await api.RefreshCsrfAsync(ct); }
        catch (ApiException error) { SecurityError = error; }
        Notify();
    }

    // Hide private content even when a network failure prevents clearing the server cookie.
    public async Task<bool> SignOutAsync()
    {
        if (SigningOut || LogoutError?.IsCoolingDown == true) return false;
        transition++;
        SigningOut = true;
        PrivateViewSuspended = true;
        LogoutError = null;
        ClearPrivate();
        Notify();
        try
        {
            try { await api.LogoutAsync(); }
            catch (ApiException error) when (error.StatusCode == 401) { /* Already expired. */ }
            PrivateViewSuspended = false;
            Apply(null, clearPrivate: true);
            await RefreshSecurityTokenAsync();
            return true;
        }
        catch (ApiException error)
        {
            LogoutError = error;
            return false;
        }
        finally { SigningOut = false; Notify(); }
    }

    private async Task HandleAccessFailureAsync(ApiException error)
    {
        if (error.StatusCode == 401)
        {
            transition++;
            PrivateViewSuspended = false;
            Apply(null, clearPrivate: true);
            api.InvalidateCsrf();
            return;
        }
        // Fail closed while discovering whether this is revocation or just Admin demotion.
        AccessUncertain = true;
        RecheckingAccess = true;
        ClearPrivate();
        Notify();
        try { await RefreshAsync(); }
        catch (ApiException) { AccessUncertain = true; }
        finally { RecheckingAccess = false; Notify(); }
    }

    private void Apply(SessionUserDto? user, bool clearPrivate = false)
    {
        var previous = User;
        User = user;
        AccessUncertain = false;
        if (clearPrivate || previous?.Id != user?.Id || previous?.Access == AccessState.Active && user?.Access != AccessState.Active ||
            previous?.Role == Role.Admin && user?.Role != Role.Admin)
        {
            ClearPrivate();
            if (previous?.Id != user?.Id) api.InvalidateCsrf();
        }
        Notify();
    }

    private void ClearPrivate()
    {
        PrivacyVersion++;
        api.InvalidateProtectedRequests();
        PrivateStateCleared?.Invoke();
    }

    private void Notify() => Changed?.Invoke();
    public void Dispose()
    {
        api.AccessFailure = null;
        refreshLock.Dispose();
    }
}
