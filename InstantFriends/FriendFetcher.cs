using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace InstantFriends;

/// <summary>
/// Header of a social-list page reply (internal packet 0x184), as read from
/// InfoProxyFriendList::AddPage (0x14096B920) and InfoProxyFreeCompanyMember::AddPage (0x14097B440).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 0x10)]
public struct PageHeader {
    [FieldOffset(0x00)] public ulong Owner;       // echoed back in follow-up requests
    [FieldOffset(0x08)] public ushort NextIndex;  // start index of the next page, 0 = last page
    [FieldOffset(0x0A)] public ushort StartIndex; // start index of this page
    [FieldOffset(0x0C)] public byte Kind;         // 2 = friend list
    [FieldOffset(0x0D)] public byte RequestId;
    [FieldOffset(0x0E)] public byte Flag;
}

/// <summary>
/// Loads the friend list in about two round trips instead of one per 10 friends.
/// Page 0 is requested the normal way. When it arrives, every other page is requested at once,
/// replies are put back in order, and the game's own "ask for the next page" requests are dropped
/// for pages that were already asked for.
/// </summary>
public sealed unsafe class FriendFetcher : IDisposable {
    private const int EntriesPerPage = 10;
    private const int EntrySize = 0x70;
    private const int PageBytes = 0x10 + EntriesPerPage * EntrySize;
    private const uint ListRequestType = 0x184;
    private const byte FriendListKind = 2;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(3);

    private delegate void AddPageDelegate(InfoProxyFriendList* proxy, nint page);
    private delegate void EndRequestDelegate(InfoProxyFriendList* proxy);
    private delegate byte SendDelegate(nint networkProxy, nint packet, int a3, int a4);
    private delegate void UpdateEntryDelegate(InfoProxyFriendList* proxy, nint packet, ulong contentId);

    private static readonly TimeSpan SnapshotDebounce = TimeSpan.FromMilliseconds(100);

    private readonly Hook<AddPageDelegate> addPageHook;
    private readonly Hook<EndRequestDelegate> endRequestHook;
    private readonly Hook<SendDelegate> sendHook;
    private readonly Hook<UpdateEntryDelegate> updateEntryHook;
    private readonly nint requestDataAddress;

    private int suppressDepth;
    private Job? job;
    private Stopwatch? requestClock;

    private bool snapshotDirty;

    // Accepting or declining a request, or a new one arriving, can change the game's list without a refresh.
    // Reading it once a second (memory only, no requests) keeps the window in step.
    private static readonly TimeSpan ListWatchInterval = TimeSpan.FromSeconds(1);
    private const int RequestInFlightOffset = 0x3ADD; // set by RequestData, cleared by EndRequest
    private readonly Stopwatch sinceListWatch = Stopwatch.StartNew();
    private ulong listSignature;

    // When the last full list load finished. For a friend the page put on your world, a status reply newer than
    // that beats the page (they may have left since); an older one is dropped, as the page is newer.
    private TimeSpan pagesLoadedAt = TimeSpan.Zero;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Stopwatch sinceSnapshot = Stopwatch.StartNew();

    // While the game's friend menu is open we lend the friend agent our window id (see OpenGameMenu).
    private bool menuPatched;
    private uint menuSavedAddonId;
    private int menuFrames;
    private bool menuSeenOpen;

    /// <summary>Raised on the game thread after the friend list finished loading.</summary>
    public event Action<IReadOnlyList<FriendEntry>, RefreshStats>? Refreshed;

    public IReadOnlyList<FriendEntry> Snapshot { get; private set; } = [];
    public RefreshStats? LastStats { get; private set; }
    /// <summary>Off when the game version is not the one these packet layouts were read from (see Plugin).</summary>
    public bool CustomPacketsAllowed { get; init; } = true;

    /// <summary>
    /// Safe Mode: load and check friends only the way the game does. Pages go one at a time (the game's own
    /// follow-up requests), and "refresh all statuses" uses the game's own check instead of the paced queue.
    /// </summary>
    public bool SafeMode { get; set; } = true;

    /// <summary>Loads pages 2-20 together. The only feature that builds its own packets (0x184).</summary>
    public bool ParallelEnabled {
        get => field && CustomPacketsAllowed && !SafeMode;
        set;
    } = true;
    public bool IsRefreshing => job is { Finished: false };

    // A request with no page back yet (no job until page 0 arrives); given up on after this long.
    private static readonly TimeSpan FirstPageTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How far the current list load is: entries the game holds so far, out of the count the last load had
    /// (200, the most, before the first one). Null when no load is running.
    /// </summary>
    public (int Loaded, int Total)? LoadProgress {
        get {
            var waiting = requestClock is { } c && c.Elapsed < FirstPageTimeout;
            if (!IsRefreshing && !waiting) return null;
            var proxy = InfoProxyFriendList.Instance();
            var loaded = proxy == null || !IsRefreshing ? 0 : (int)proxy->InfoProxyCommonList.InfoProxyPageInterface.InfoProxyInterface.EntryCount;
            var total = Math.Max(Snapshot.Count > 0 ? Snapshot.Count : MaxFriends, loaded);
            return (Math.Min(loaded, total), total);
        }
    }

    /// <summary>After each refresh, ask for the status of every friend on another world (the game's per-row button).</summary>
    public int CrossWorldRequested { get; private set; }
    public int CrossWorldReplies { get; private set; }

    public FriendFetcher() {
        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null) throw new InvalidOperationException("InfoProxyFriendList is not available yet.");

        var vtbl = *(nint**)proxy;
        requestDataAddress = vtbl[3];
        var endRequestAddress = vtbl[10];
        var addPageAddress = vtbl[11];
        var sendAddress = FindSendFunction(requestDataAddress);
        var updateEntryAddress = vtbl[9]; // one friend's info from the 0x39C reply (0x14096D030)

        Services.Log.Info($"Friend list hooks: RequestData 0x{requestDataAddress:X}, EndRequest 0x{endRequestAddress:X}, AddPage 0x{addPageAddress:X}, Send 0x{sendAddress:X}");

        addPageHook = Services.GameInterop.HookFromAddress<AddPageDelegate>(addPageAddress, AddPageDetour);
        endRequestHook = Services.GameInterop.HookFromAddress<EndRequestDelegate>(endRequestAddress, EndRequestDetour);
        sendHook = Services.GameInterop.HookFromAddress<SendDelegate>(sendAddress, SendDetour);
        updateEntryHook = Services.GameInterop.HookFromAddress<UpdateEntryDelegate>(updateEntryAddress, UpdateEntryDetour);

        addPageHook.Enable();
        endRequestHook.Enable();
        sendHook.Enable();
        updateEntryHook.Enable();

        Services.Framework.Update += OnFrameworkUpdate;

        if (proxy->InfoProxyCommonList.InfoProxyPageInterface.InfoProxyInterface.EntryCount > 0) {
            Snapshot = ApplyReplies(ReadEntries(&proxy->InfoProxyCommonList));
        }
    }

    public void Dispose() {
        Services.Framework.Update -= OnFrameworkUpdate;
        addPageHook.Dispose();
        endRequestHook.Dispose();
        sendHook.Dispose();
        updateEntryHook.Dispose();
        RestoreMenuOwner();
    }

    /// <summary>Starts a refresh unless one is already running. Must be called on the game thread.</summary>
    public bool Refresh() {
        if (IsRefreshing) return false;

        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null) return false;

        requestClock = Stopwatch.StartNew();
        var requestData = (delegate* unmanaged<InfoProxyFriendList*, byte>)requestDataAddress;
        requestData(proxy);
        return true;
    }

    // RequestData builds the 0x184 packet with "mov dword [rsp+20h], 184h" and then calls the send function.
    // Finding that call at runtime keeps working when the function moves between patches.
    private static nint FindSendFunction(nint requestData) {
        var code = (byte*)requestData;
        for (var i = 0; i < 0x200; i++) {
            if (code[i] == 0xC7 && code[i + 1] == 0x44 && code[i + 2] == 0x24 &&
                code[i + 4] == 0x84 && code[i + 5] == 0x01 && code[i + 6] == 0x00 && code[i + 7] == 0x00) {
                for (var j = i + 8; j < i + 0x40; j++) {
                    if (code[j] != 0xE8) continue;
                    var rel = *(int*)(code + j + 1);
                    return (nint)(code + j + 5 + rel);
                }
            }
        }

        throw new InvalidOperationException("Could not find the social list send call in InfoProxyFriendList::RequestData.");
    }

    private void AddPageDetour(InfoProxyFriendList* proxy, nint page) {
        try {
            HandlePage(proxy, page);
        }
        catch (Exception e) {
            Services.Log.Error(e, "AddPage detour failed, passing the page to the game.");
            addPageHook.Original(proxy, page);
        }
    }

    private void HandlePage(InfoProxyFriendList* proxy, nint page) {
        var header = (PageHeader*)page;
        var currentRequestId = proxy->InfoProxyCommonList.InfoProxyPageInterface.CurrentRequestId;

        Services.Log.Debug($"Page req={header->RequestId} (current {currentRequestId}) start={header->StartIndex} next={header->NextIndex} kind={header->Kind} owner=0x{header->Owner:X} flag={header->Flag} entries={CountEntries(page)} t={job?.Clock.ElapsedMilliseconds ?? -1}ms");

        // A page for an old request: the game drops it, so we do too (and keep its own behaviour).
        if (header->RequestId != currentRequestId) {
            addPageHook.Original(proxy, page);
            return;
        }

        if (header->StartIndex == 0) {
            StartJob(proxy, page);
            return;
        }

        if (job is null || job.RequestId != header->RequestId) {
            addPageHook.Original(proxy, page);
            return;
        }

        if (job.Finished || header->StartIndex < job.Expected) {
            job.Dropped++;
            return;
        }

        job.LastProgress = job.Clock.Elapsed;

        if (header->StartIndex > job.Expected) {
            job.Buffered[header->StartIndex] = new Span<byte>((void*)page, PageBytes).ToArray();
            return;
        }

        ProcessInOrder(proxy, page);

        while (!job.Finished && job.Buffered.Remove(job.Expected, out var buffered)) {
            fixed (byte* p = buffered) {
                ProcessInOrder(proxy, (nint)p);
            }
        }
    }

    private void StartJob(InfoProxyFriendList* proxy, nint page) {
        var header = (PageHeader*)page;
        var target = Snapshot.Count;

        job = new Job(header->RequestId, ParallelEnabled && target > 2 * EntriesPerPage, requestClock ?? Stopwatch.StartNew()) {
            Owner = header->Owner,
            Kind = header->Kind,
            Flag = header->Flag,
        };
        requestClock = null;
        job.LastProgress = job.Clock.Elapsed;

        // The game handles page 0 itself and asks for page 10 the normal way.
        // Count first: on the last page the game calls EndRequest from inside AddPage.
        job.PagesProcessed = 1;
        addPageHook.Original(proxy, page);

        if (header->NextIndex == 0) {
            Finish();
            return;
        }

        job.Expected = header->NextIndex;
        job.Requested.Add(header->NextIndex);

        if (!job.Parallel) return;

        var networkProxy = Framework.Instance()->NetworkModuleProxy;
        if (networkProxy == null) return;

        var packet = stackalloc byte[0x1000];
        for (var index = header->NextIndex + EntriesPerPage; index < target; index += EntriesPerPage) {
            new Span<byte>(packet, 0x1000).Clear();
            *(uint*)packet = ListRequestType;
            *(ulong*)(packet + 0x08) = 0x20;
            *(ulong*)(packet + 0x20) = header->Owner;
            *(ushort*)(packet + 0x28) = (ushort)index;
            packet[0x2A] = header->Kind;
            packet[0x2B] = header->RequestId;
            packet[0x2C] = header->Flag;

            sendHook.Original((nint)networkProxy, (nint)packet, 0, 0);
            job.Requested.Add((ushort)index);
            job.ParallelSent++;
        }

        Services.Log.Debug($"Sent {job.ParallelSent} page requests at once (target {target} friends).");
    }

    private void ProcessInOrder(InfoProxyFriendList* proxy, nint page) {
        var header = (PageHeader*)page;
        var next = header->NextIndex;

        // Count first: on the last page the game calls EndRequest from inside AddPage.
        job!.PagesProcessed++;

        // Drop the game's follow-up request when we already asked for that page.
        suppressDepth++;
        try {
            addPageHook.Original(proxy, page);
        }
        finally {
            suppressDepth--;
        }

        if (next == 0) {
            Finish();
            return;
        }

        job.Expected = next;
        job.Requested.Add(next);
    }

    private byte SendDetour(nint networkProxy, nint packet, int a3, int a4) {
        if (suppressDepth > 0 && job is { Finished: false } && *(uint*)packet == ListRequestType &&
            *(byte*)(packet + 0x2A) == FriendListKind && job.Requested.Contains(*(ushort*)(packet + 0x28))) {
            job.Suppressed++;
            return 1;
        }

        return sendHook.Original(networkProxy, packet, a3, a4);
    }

    private void EndRequestDetour(InfoProxyFriendList* proxy) {
        endRequestHook.Original(proxy);

        try {
            pagesLoadedAt = clock.Elapsed;
            Snapshot = ApplyReplies(ReadEntries(&proxy->InfoProxyCommonList));
            listSignature = ListSignature(proxy);

            var stats = job is null
                ? new RefreshStats(Snapshot.Count, 0, 0, false, false)
                : new RefreshStats(Snapshot.Count, job.PagesProcessed, job.Clock.ElapsedMilliseconds, job.Parallel && job.ParallelSent > 0, job.StalledFallback);

            if (job is not null) {
                Services.Log.Info($"Friend list loaded: {stats.Count} friends, {stats.Pages} pages, {stats.ElapsedMs} ms, parallel={stats.Parallel} (sent {job.ParallelSent} at once, dropped {job.Suppressed} follow-ups, ignored {job.Dropped} duplicate pages, fallback={job.StalledFallback}).");
                job.Finished = true;
            }

            LastStats = stats;
            Refreshed?.Invoke(Snapshot, stats);
        }
        catch (Exception e) {
            Services.Log.Error(e, "Could not read the friend list after EndRequest.");
        }
    }

    private void Finish() {
        if (job is null) return;
        job.Finished = true;
        job.Buffered.Clear();
    }

    // If a page we asked for never comes back, ask for it the normal way and stop doing parallel
    // requests for this session, so the list can't get stuck half loaded.
    private void OnFrameworkUpdate(IFramework framework) {
        SendCrossWorld();
        WatchGameStatusCheck();
        WatchList();
        PublishUpdates();
        WatchMenu();
        CheckStall();
    }

    private void CheckStall() {
        if (job is not { Finished: false } || !job.Parallel) return;
        if (job.Clock.Elapsed - job.LastProgress < StallTimeout) return;

        var networkProxy = Framework.Instance()->NetworkModuleProxy;
        if (networkProxy == null || job.StalledFallback) {
            Services.Log.Warning("Friend list refresh stalled; giving up on this refresh.");
            Finish();
            return;
        }

        Services.Log.Warning($"Page {job.Expected} never arrived after parallel requests; asking for it the normal way and turning parallel loading off for this session.");
        ParallelEnabled = false;
        job.StalledFallback = true;
        job.LastProgress = job.Clock.Elapsed;

        var packet = stackalloc byte[0x1000];
        new Span<byte>(packet, 0x1000).Clear();
        *(uint*)packet = ListRequestType;
        *(ulong*)(packet + 0x08) = 0x20;
        *(ulong*)(packet + 0x20) = job.Owner;
        *(ushort*)(packet + 0x28) = job.Expected;
        packet[0x2A] = job.Kind;
        packet[0x2B] = job.RequestId;
        packet[0x2C] = job.Flag;
        sendHook.Original((nint)networkProxy, (nint)packet, 0, 0);

        // Further pages arrive one by one again, so the game's own follow-ups must go out.
        job.Requested.Clear();
    }

    // --- Cross-world status -------------------------------------------------------------------
    // The page reply leaves friends on other worlds with stale status. The game's per-row button
    // (AgentFriendlist event 0x6B) calls RequestFriendInfo, which sends 0x39C for one friend.
    // The client has no limit on these, but the server answers at most one about every 2.5 s, counted from
    // the last request it answered, and drops the rest. Measured over 318 requests: sent under 2 s after
    // the last answered one, 0 of 8 answered; 2-3 s, 50 of 124; 3 s or more, 184 of 184. 189 sent at once
    // got 1 answer. So sending several at once gains nothing, and they go one at a time at that pace.

    // Replies took 140-485 ms in testing. This only decides when to move on from a friend the server
    // doesn't answer for (some never get one); it doesn't change the pace.
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMilliseconds(1000);
    private static readonly TimeSpan RecentlyChecked = TimeSpan.FromSeconds(20);

    /// <summary>Time from the last answered request to the next one. Set with /ifl pace.</summary>
    public TimeSpan StatusPace { get; set; } = TimeSpan.FromMilliseconds(2800);

    private readonly LinkedList<ulong> statusQueue = new();
    private readonly Dictionary<ulong, int> statusRetries = [];
    private ulong awaitingReply;
    private TimeSpan awaitingSince;
    // Not TimeSpan.MinValue: "now - MinValue" overflows and threw every frame.
    private TimeSpan lastAnsweredSent = TimeSpan.Zero;

    /// <summary>Latest single-friend reply per content id; shown instead of the stale page data.</summary>
    private readonly Dictionary<ulong, StatusReply> statusReplies = [];

    // Reply layout (InfoProxyCommonList 0x14095CA20): +0x00 u64 (copied to entry +0x10, zero in practice),
    // +0x08 content id, +0x10 home world, +0x12 current world, +0x14 status, +0x16 name.
    // Status, from replies compared with the game's own list: 0 online, 1 offline, 2 no data (home and
    // world 0, no name; the game shows offline with no location). The game ignores 3 and keeps 0-2.
    private readonly record struct StatusReply(ushort HomeWorld, ushort World, ushort Kind, TimeSpan At) {
        public bool Online => Kind == 0;
    }

    public int CrossWorldPending => gameCheckActive
        ? Math.Max(0, CrossWorldRequested - CrossWorldReplies)
        : statusQueue.Count + (awaitingReply != 0 ? 1 : 0);

    /// <summary>Rough time until every queued friend is checked.</summary>
    public TimeSpan CrossWorldRemaining => StatusPace * CrossWorldPending;

    /// <summary>Starts checking the status of every friend on another world. Separate from Refresh.</summary>
    public int RefreshStatuses() {
        // The game's own check writes one byte of the friend list, so only on the tested game version.
        if (SafeMode && CustomPacketsAllowed) StartGameStatusCheck();
        else QueueCrossWorld();
        return CrossWorldRequested;
    }

    // --- The game's own "retrieve online status for friends on other worlds" ------------------------------
    // AgentFriendlist sets this byte of the list (0x14096D8E0) and loads the list. While it is set, AddPage
    // (0x14096B920) and EndRequest (0x14096AFC0) hand the friends the game counts as on another world and not
    // yet checked (slot 21, 0x14095CC70) to InfoModule (0x140957870), which sends them to the server 10 per
    // request (0x2BB) on its own timer (0x140957690). EndRequest clears the byte. Replies come back through
    // the same slot 9 as single checks, so UpdateEntryDetour sees them.
    private const int GameStatusCheckOffset = 0x3AE1;
    private static readonly TimeSpan GameCheckQuiet = TimeSpan.FromSeconds(10);
    private bool gameCheckActive;
    private TimeSpan gameCheckLastActivity;
    private TimeSpan gameCheckLastRead;

    /// <summary>True while the game's own status check is running (Safe Mode's "refresh all statuses").</summary>
    public bool GameStatusCheckActive => gameCheckActive;

    private void StartGameStatusCheck() {
        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null) return;

        statusQueue.Clear();
        statusRetries.Clear();
        *((byte*)proxy + GameStatusCheckOffset) = 1;
        CrossWorldRequested = Snapshot.Count(f => f.OnOtherWorld && !f.PendingRequest);
        CrossWorldReplies = 0;
        gameCheckActive = CrossWorldRequested > 0;
        gameCheckLastActivity = clock.Elapsed;
        Services.Log.Info($"Asking the game to check the status of {CrossWorldRequested} friends on other worlds, the way it does itself.");

        // The game queues the checks while the list loads, so load it unless a load is already running.
        if (!IsRefreshing) Refresh();
    }

    private void WatchGameStatusCheck() {
        if (!gameCheckActive) return;
        if (IsRefreshing) gameCheckLastActivity = clock.Elapsed; // the game only queues them while it loads

        // The game writes the answers into its list itself. Re-read it once a second so they show even if
        // they arrive some way other than the single-check reply the plugin hooks.
        else if (clock.Elapsed - gameCheckLastRead > TimeSpan.FromSeconds(1)) {
            gameCheckLastRead = clock.Elapsed;
            snapshotDirty = true;
        }
        // Done when every friend answered, or when nothing has come back for a while (some never answer).
        if (CrossWorldReplies >= CrossWorldRequested || clock.Elapsed - gameCheckLastActivity > GameCheckQuiet) {
            gameCheckActive = false;
            Services.Log.Info($"Game status check done: {Math.Min(CrossWorldReplies, CrossWorldRequested)}/{CrossWorldRequested} answered.");
        }
    }

    /// <summary>True while a friend's status check is queued or waiting for its reply.</summary>
    public bool IsStatusPending(ulong contentId) => awaitingReply == contentId || statusQueue.Contains(contentId);

    private void QueueCrossWorld() {
        statusQueue.Clear();
        statusRetries.Clear();

        // Friends shown online first: those are the ones that are wrong when someone logged out or moved.
        // Friends checked in the last few seconds go last, so pressing Refresh twice doesn't redo them first.
        var now = clock.Elapsed;
        var online = new List<ulong>();
        var rest = new List<ulong>();
        var recent = new List<ulong>();
        foreach (var friend in Snapshot) {
            if (!friend.OnOtherWorld || friend.PendingRequest) continue;
            if (statusReplies.TryGetValue(friend.ContentId, out var r) && now - r.At < RecentlyChecked) recent.Add(friend.ContentId);
            else if (friend.IsOnline) online.Add(friend.ContentId);
            else rest.Add(friend.ContentId);
        }
        foreach (var id in online) statusQueue.AddLast(id);
        foreach (var id in rest) statusQueue.AddLast(id);
        foreach (var id in recent) statusQueue.AddLast(id);

        CrossWorldRequested = statusQueue.Count;
        CrossWorldReplies = 0;
        Services.Log.Info($"Checking the status of {CrossWorldRequested} friends on other worlds, one every {StatusPace.TotalMilliseconds:0} ms (about {CrossWorldRemaining.TotalSeconds:0} s).");
    }

    /// <summary>Asks for one friend's status right away, ahead of the queue.</summary>
    public bool CheckNow(string nameContains) {
        foreach (var f in Snapshot) {
            if (!f.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase)) continue;
            CheckNow(f.ContentId);
            return true;
        }
        return false;
    }

    public void CheckNow(ulong contentId) {
        if (awaitingReply == contentId) return;
        if (!statusQueue.Remove(contentId)) CrossWorldRequested++;
        statusQueue.AddFirst(contentId);
    }

    private void SendCrossWorld() {
        if (IsRefreshing) return;
        var now = clock.Elapsed;

        if (awaitingReply != 0) {
            if (now - awaitingSince < ReplyTimeout) return;

            // No answer: either the server limited us or it never answers for this friend. Try once more
            // at the end. A dropped request doesn't restart the server's wait, so the next can go at once.
            var retries = statusRetries.GetValueOrDefault(awaitingReply);
            if (retries < 1) {
                statusRetries[awaitingReply] = retries + 1;
                statusQueue.AddLast(awaitingReply);
            }
            Services.Log.Debug($"No status reply for {NameOf(awaitingReply)} after {ReplyTimeout.TotalMilliseconds:0} ms (sent {(awaitingSince - lastAnsweredSent).TotalMilliseconds:0} ms after the last answered one).");
            awaitingReply = 0;
        }

        if (statusQueue.Count == 0 || now - lastAnsweredSent < StatusPace) return;

        var agent = AgentFriendlist.Instance();
        if (agent == null) return;

        var contentId = statusQueue.First!.Value;
        statusQueue.RemoveFirst();
        awaitingReply = contentId;
        awaitingSince = now;
        agent->RequestFriendInfo(contentId);
    }

    private void UpdateEntryDetour(InfoProxyFriendList* proxy, nint packet, ulong contentId) {
        updateEntryHook.Original(proxy, packet, contentId);

        // The function is shared by every InfoProxyCommonList; only the friend list matters here.
        if (proxy != InfoProxyFriendList.Instance()) return;

        try {
            // Reply layout as InfoProxyCommonList 0x14095CA20 reads it.
            var reply = new StatusReply(*(ushort*)(packet + 0x10), *(ushort*)(packet + 0x12), *(ushort*)(packet + 0x14), clock.Elapsed);
            if (reply.Kind <= 2) statusReplies[contentId] = reply;
            CrossWorldReplies++;
            gameCheckLastActivity = clock.Elapsed;
            snapshotDirty = true;

            var latency = "";
            if (contentId == awaitingReply) {
                latency = $" after {(clock.Elapsed - awaitingSince).TotalMilliseconds:0} ms";
                latency += $", {(awaitingSince - lastAnsweredSent).TotalMilliseconds:0} ms after the last answered one";
                lastAnsweredSent = awaitingSince;
                awaitingReply = 0;
            }

            var state = reply.Kind switch { 0 => "online", 1 => "offline", 2 => "no data", _ => $"ignored ({reply.Kind})" };
            // Debug only: friend names don't belong in a log people paste when asking for help.
            Services.Log.Debug($"Status reply for {NameOf(contentId)}{latency}: {state}, home {reply.HomeWorld}, world {reply.World}");
        }
        catch (Exception e) {
            Services.Log.Error(e, "Could not read a status reply.");
        }
    }

    private string NameOf(ulong contentId) {
        foreach (var f in Snapshot) if (f.ContentId == contentId) return f.Name;
        return $"0x{contentId:X}";
    }

    private static byte* FindEntry(InfoProxyFriendList* proxy, ulong contentId) {
        var common = &proxy->InfoProxyCommonList;
        var count = (int)common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        for (var i = 0; i < count; i++) {
            if (common->CharData[i].ContentId == contentId) return (byte*)(common->CharData + i);
        }
        return null;
    }

    /// <summary>Writes the raw 0x70-byte entries of friends whose name contains the text to the log.</summary>
    public void Dump(string nameContains) {
        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null) return;
        var common = &proxy->InfoProxyCommonList;
        var count = (int)common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        for (var i = 0; i < count; i++) {
            var c = common->CharData + i;
            if (!c->NameString.Contains(nameContains, StringComparison.OrdinalIgnoreCase)) continue;
            var bytes = new ReadOnlySpan<byte>(c, EntrySize);
            Services.Log.Info($"Entry {i} {c->NameString}: {Convert.ToHexString(bytes)}");
        }
    }

    private void WatchList() {
        if (IsRefreshing || sinceListWatch.Elapsed < ListWatchInterval) return;
        sinceListWatch.Restart();

        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null || *((byte*)proxy + RequestInFlightOffset) != 0) return;

        var signature = ListSignature(proxy);
        if (signature == listSignature) return;
        listSignature = signature;
        snapshotDirty = true;
    }

    // Who is in the list and whether each is a friend or a request; status changes are left out on purpose.
    private static ulong ListSignature(InfoProxyFriendList* proxy) {
        var common = &proxy->InfoProxyCommonList;
        var count = (int)common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        var hash = 14695981039346656037ul ^ (ulong)count;
        for (var i = 0; i < count; i++) {
            var c = common->CharData + i;
            hash = (hash ^ c->ContentId) * 1099511628211ul;
            hash = (hash ^ (byte)(c->ExtraFlags & 0xF0)) * 1099511628211ul;
        }
        return hash;
    }

    private void PublishUpdates() {
        if (IsRefreshing || sinceSnapshot.Elapsed < SnapshotDebounce) return;

        if (!snapshotDirty) return;

        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null) return;

        snapshotDirty = false;
        sinceSnapshot.Restart();
        try {
            var fresh = ApplyReplies(ReadEntries(&proxy->InfoProxyCommonList));
            Snapshot = fresh;
            if (LastStats is { } stats) Refreshed?.Invoke(Snapshot, stats);
        }
        catch (Exception e) {
            Services.Log.Error(e, "Could not read the friend list after a status update.");
        }
    }

    // --- The game's friend right-click menu ------------------------------------------------------
    // AgentFriendlist::ReceiveEvent (0x14051C3C0), event 0 with values (1, list index), builds the same
    // menu the Social window shows and opens it for the agent's AddonId. Several of its items only act
    // when the menu's owner equals that AddonId, so we lend the agent our window id until the menu
    // (and anything it opened) is gone.

    public bool OpenGameMenu(ulong contentId, uint ownerAddonId) {
        var agent = AgentFriendlist.Instance();
        var proxy = InfoProxyFriendList.Instance();
        if (agent == null || proxy == null) return false;

        var common = &proxy->InfoProxyCommonList;
        var count = (int)common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        var index = -1;
        for (var i = 0; i < count; i++) {
            if (common->CharData[i].ContentId == contentId) {
                index = i;
                break;
            }
        }
        if (index < 0) return false;

        if (!menuPatched) menuSavedAddonId = agent->AgentInterface.AddonId;
        agent->AgentInterface.AddonId = ownerAddonId;
        menuPatched = true;
        menuFrames = 0;
        menuSeenOpen = false;

        var values = stackalloc AtkValue[2];
        values[0].SetInt(1);
        values[1].SetInt(index);
        AtkValue result;
        agent->AgentInterface.ReceiveEvent(&result, values, 2, 0);
        return true;
    }

    private void WatchMenu() {
        if (!menuPatched) return;
        menuFrames++;

        var context = AgentContext.Instance();
        var open = context != null && context->AgentInterface.IsAgentActive();
        var yesNo = Services.GameGui.GetAddonByName("SelectYesno").Address != 0;
        if (open || yesNo) {
            menuSeenOpen = true;
            return;
        }

        // Give the menu a moment to appear before deciding it has closed.
        if (menuSeenOpen || menuFrames > 30) RestoreMenuOwner();
    }

    private void RestoreMenuOwner() {
        if (!menuPatched) return;
        menuPatched = false;

        var agent = AgentFriendlist.Instance();
        if (agent != null) agent->AgentInterface.AddonId = menuSavedAddonId;
    }

    private static int CountEntries(nint page) {
        var count = 0;
        for (var i = 0; i < EntriesPerPage; i++) {
            if (*(ulong*)(page + 0x10 + i * EntrySize) == 0) break;
            count++;
        }
        return count;
    }

    // Read by the game's "Oldest" comparator (friend vtable slot 25, 0x14096DC20): uint per friend number.
    private const int FriendSinceTable = 0x37B0;
    private const int TravelFlagsOffset = 0x30; // see FriendEntry.TravelFlags
    private const int MaxFriends = 200;

    // A single-friend reply is newer than the page data for that friend, so it wins.
    private List<FriendEntry> ApplyReplies(List<FriendEntry> entries) {
        for (var i = 0; i < entries.Count; i++) {
            if (!statusReplies.TryGetValue(entries[i].ContentId, out var reply)) continue;

            var e = entries[i];
            if (!e.OnOtherWorld) {
                if (reply.At < pagesLoadedAt) {
                    statusReplies.Remove(e.ContentId);
                    continue;
                }

                // Still online on the world the page says: keep the page's zone and job.
                if (reply.Online && (reply.World == e.CurrentWorld || reply.World is 0 or 0xFFFF)) {
                    entries[i] = e with { Checked = true };
                    continue;
                }
            }

            // The reply has no online-status icons, so keep the page's when it already says online.
            var status = reply.Online ? (e.IsOnline ? e.Status : FriendEntry.OnlineBit) : 0ul;
            var world = reply.Online && reply.World is > 0 and < 0xFFFF ? reply.World : e.CurrentWorld;
            entries[i] = e with { Status = status, CurrentWorld = world, Location = 0, Job = 0, Checked = true };
        }
        return entries;
    }

    /// <summary>
    /// Reads any of the Social window's lists (friends, party members, search results): they share
    /// InfoProxyCommonList and its 0x70-byte entries. Friend number, friend-since and request flags are
    /// friend-list only.
    /// </summary>
    internal static List<FriendEntry> ReadEntries(InfoProxyCommonList* common, SocialList source = SocialList.Friends) {
        var friends = source == SocialList.Friends;
        var count = (int)common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        var list = new List<FriendEntry>(count);

        for (var i = 0; i < count; i++) {
            var c = common->CharData + i;
            if (c->ContentId == 0) continue;

            var number = friends ? *(ushort*)((byte*)c + 0x24) : (ushort)i;

            list.Add(new FriendEntry(
                c->ContentId,
                c->NameString,
                c->FCTagString,
                c->HomeWorld,
                c->CurrentWorld,
                c->Location,
                c->Job,
                (ulong)c->State,
                c->Group,
                c->IsOtherServer,
                friends ? (byte)(c->ExtraFlags & 0xF0) : FriendEntry.RelationFriend,
                number,
                friends && number < MaxFriends ? *(uint*)((byte*)common + FriendSinceTable + number * 4) : 0,
                (byte)c->GrandCompany,
                (byte)c->ClientLanguage,
                (byte)c->Languages,
                *((byte*)c + TravelFlagsOffset)) { Source = source });
        }

        return list;
    }

    private sealed class Job(byte requestId, bool parallel, Stopwatch clock) {
        public byte RequestId { get; } = requestId;
        public bool Parallel { get; } = parallel;
        public Stopwatch Clock { get; } = clock;
        public ulong Owner { get; init; }
        public byte Kind { get; init; }
        public byte Flag { get; init; }
        public TimeSpan LastProgress { get; set; }
        public ushort Expected { get; set; }
        public HashSet<ushort> Requested { get; } = [];
        public Dictionary<ushort, byte[]> Buffered { get; } = [];
        public bool Finished { get; set; }
        public bool StalledFallback { get; set; }
        public int PagesProcessed { get; set; }
        public int ParallelSent { get; set; }
        public int Suppressed { get; set; }
        public int Dropped { get; set; }
    }
}

public sealed record RefreshStats(int Count, int Pages, long ElapsedMs, bool Parallel, bool Fallback);
