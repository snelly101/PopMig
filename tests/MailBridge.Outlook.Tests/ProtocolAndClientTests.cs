using System.Collections.Concurrent;
using System.Text.Json;
using MailBridge.Connectors.Outlook;
using MailBridge.Core;
using MailBridge.Outlook.Protocol;
using static MailBridge.Outlook.Tests.TestSupport;

namespace MailBridge.Outlook.Tests;

public class ProtocolTests
{
    [Fact]
    public void Request_round_trips_with_camel_case_names_and_no_nulls()
    {
        var text = OutlookProtocol.Serialise(OutlookProtocol.Request(7, Ops.FetchMime, new FetchMimeArgs { StoreId = "S", FolderId = "F", ItemId = "I", OutFile = "/tmp/x.eml" }));
        Assert.DoesNotContain("\n", text);
        Assert.Contains("\"op\":\"fetchMime\"", text);
        Assert.Contains("\"storeId\":\"S\"", text);
        Assert.Contains("\"outFile\":\"/tmp/x.eml\"", text);
        Assert.DoesNotContain("null", text);

        var line = OutlookProtocol.TryParse(text)!;
        Assert.True(line.IsRequest);
        Assert.False(line.IsResponse);
        Assert.Equal(OutlookProtocol.Version, line.V);
        Assert.Equal(7, line.Id);
        var args = OutlookProtocol.FromElement<FetchMimeArgs>(line.Args)!;
        Assert.Equal(("S", "F", "I"), (args.StoreId, args.FolderId, args.ItemId));
    }

    [Fact]
    public void Responses_carry_the_request_id_and_errors_carry_a_machine_code()
    {
        var ok = OutlookProtocol.TryParse(OutlookProtocol.Serialise(OutlookProtocol.Success(3, new PingResult { OutlookRunning = true })))!;
        Assert.True(ok.IsResponse);
        Assert.Equal(3, ok.Id);
        Assert.True(OutlookProtocol.FromElement<PingResult>(ok.Result)!.OutlookRunning);
        Assert.Null(ok.More);

        var partial = OutlookProtocol.TryParse(OutlookProtocol.Serialise(OutlookProtocol.Success(3, new ListItemsResult(), more: true)))!;
        Assert.True(partial.More);

        var failed = OutlookProtocol.TryParse(OutlookProtocol.Serialise(OutlookProtocol.Failure(4, ErrorCodes.StoreUnavailable, "gone")))!;
        Assert.True(failed.IsResponse);
        Assert.False(failed.Ok);
        Assert.Equal(4, failed.Id);
        Assert.Equal("store-unavailable", failed.Error!.Code);
        Assert.Equal("gone", failed.Error.Message);
    }

    [Fact]
    public void Events_have_no_id_and_a_null_folder_means_rediscover()
    {
        var text = OutlookProtocol.Serialise(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = "S", FolderId = null }));
        var line = OutlookProtocol.TryParse(text)!;
        Assert.True(line.IsEvent);
        Assert.Null(line.Id);
        var data = OutlookProtocol.FromElement<ChangeHintData>(line.Data)!;
        Assert.Equal("S", data.StoreId);
        Assert.Null(data.FolderId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{\"id\":")]
    [InlineData("[1,2]")]
    public void Malformed_lines_are_rejected_without_throwing(string text) => Assert.Null(OutlookProtocol.TryParse(text));

    [Fact]
    public void The_required_error_codes_and_store_kinds_are_spelled_as_specified()
    {
        Assert.Equal(
            ["outlook-not-running", "store-unavailable", "folder-not-found", "item-not-found", "security-prompt-denied", "new-outlook-unsupported", "profile-changed", "internal"],
            new[] { ErrorCodes.OutlookNotRunning, ErrorCodes.StoreUnavailable, ErrorCodes.FolderNotFound, ErrorCodes.ItemNotFound, ErrorCodes.SecurityPromptDenied, ErrorCodes.NewOutlookUnsupported, ErrorCodes.ProfileChanged, ErrorCodes.Internal });
        Assert.Equal(
            ["pop3-delivery-pst", "imap", "exchange-ost", "archive-pst", "other"],
            new[] { StoreKinds.Pop3DeliveryPst, StoreKinds.Imap, StoreKinds.ExchangeOst, StoreKinds.ArchivePst, StoreKinds.Other });
        Assert.Equal(["changeHint", "outlookClosed", "outlookAvailable"], new[] { Events.ChangeHint, Events.OutlookClosed, Events.OutlookAvailable });
    }

    [Fact]
    public void Wire_flags_match_the_core_flags()
    {
        Assert.Equal((int)MailFlags.Seen, WireFlags.Seen);
        Assert.Equal((int)MailFlags.Flagged, WireFlags.Flagged);
        Assert.Equal((int)MailFlags.Answered, WireFlags.Answered);
        Assert.Equal((int)MailFlags.Draft, WireFlags.Draft);
        Assert.Equal((int)MailFlags.Forwarded, WireFlags.Forwarded);
    }
}

public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() { lock (this) return _now; }
    public void Advance(TimeSpan by) { lock (this) _now += by; }
}

public class HelperClientTests
{
    [Fact]
    public async Task Starts_the_helper_lazily_and_greets_it()
    {
        var fake = new FakeHelper();
        await using var client = new OutlookHelperClient(fake, FastOptions());
        Assert.Equal(0, fake.Starts);
        Assert.Null(client.LastHello);

        var ping = await client.PingAsync(CancellationToken.None);

        Assert.True(ping.OutlookRunning);
        Assert.Equal(1, fake.Starts);
        Assert.Equal(64, client.LastHello!.HelperBitness);
        Assert.Equal("Outlook", client.LastHello.ProfileName);
        Assert.Equal(Ops.Hello, fake.Requests.First().Op); // the handshake comes before anything else
    }

    [Fact]
    public async Task Concurrent_requests_are_matched_to_their_own_answers_even_out_of_order()
    {
        var fake = new FakeHelper();
        for (var i = 0; i < 40; i++)
            fake.Items[$"F{i}"] = [new FakeItem { Id = $"ITEM-{i}", Flags = i % 2 }];
        // Earlier requests answer later, so answers arrive in roughly reverse order.
        fake.Delay = r => r.Op == Ops.ListItems ? TimeSpan.FromMilliseconds(Math.Max(0, 200 - 5 * (int)(r.Id ?? 0))) : TimeSpan.Zero;
        await using var client = new OutlookHelperClient(fake, FastOptions());

        var tasks = Enumerable.Range(0, 40).Select(i => client.ListItemsAsync(new FolderArgs { StoreId = fake.StoreId, FolderId = $"F{i}" }, CancellationToken.None)).ToArray();
        var results = await Task.WhenAll(tasks);

        for (var i = 0; i < 40; i++)
        {
            var only = Assert.Single(results[i].Items);
            Assert.Equal($"ITEM-{i}", only.Id);
            Assert.Equal(i % 2, only.Flags);
        }
        Assert.Equal(1, fake.Starts); // one process served them all
        Assert.Equal(40, fake.RequestsOf(Ops.ListItems).Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public async Task Partial_responses_are_merged_and_an_interruption_is_preserved()
    {
        var fake = new FakeHelper { ListPageSize = 2 };
        fake.Items["F"] = [.. Enumerable.Range(1, 5).Select(i => new FakeItem { Id = $"I{i}" })];
        await using var client = new OutlookHelperClient(fake, FastOptions());

        var whole = await client.ListItemsAsync(new FolderArgs { StoreId = fake.StoreId, FolderId = "F" }, CancellationToken.None);
        Assert.Equal(["I1", "I2", "I3", "I4", "I5"], whole.Items.Select(i => i.Id));
        Assert.True(whole.Complete);
        Assert.Equal("epoch-1", whole.Epoch);

        fake.IncompleteReason = "Outlook interrupted the listing after 5 items";
        var cut = await client.ListItemsAsync(new FolderArgs { StoreId = fake.StoreId, FolderId = "F" }, CancellationToken.None);
        Assert.False(cut.Complete);
        Assert.Equal("Outlook interrupted the listing after 5 items", cut.IncompleteReason);
    }

    [Fact]
    public async Task A_request_that_is_never_answered_times_out_and_the_client_stays_usable()
    {
        var fake = new FakeHelper { Behave = r => r.Op == Ops.ListProfilesAndStores ? Behaviour.Drop : Behaviour.Answer };
        // The limit also applies to the ping below, which must be answered inside it even on a busy build machine.
        await using var client = new OutlookHelperClient(fake, FastOptions(requestTimeout: TimeSpan.FromMilliseconds(1500)));

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.ListProfilesAndStoresAsync(CancellationToken.None));
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 1.4, 30);
        Assert.Contains("within 1.5 s", ex.Message);
        Assert.Equal(ErrorClass.Unavailable, ErrorClass.Classify(ex));

        Assert.True((await client.PingAsync(CancellationToken.None)).OutlookRunning);
        Assert.Equal(1, fake.Starts); // a single timeout does not cost the helper its life
    }

    [Fact]
    public async Task Partial_responses_restart_the_silence_timer()
    {
        var fake = new FakeHelper();
        var limit = TimeSpan.FromSeconds(3);
        await using var client = new OutlookHelperClient(fake, FastOptions(requestTimeout: limit));
        await client.PingAsync(CancellationToken.None);
        var process = fake.Current!;
        fake.Behave = r => r.Op == Ops.ListItems ? Behaviour.Drop : Behaviour.Answer; // the test answers by hand

        var started = DateTime.UtcNow;
        var task = client.ListItemsAsync(new FolderArgs { StoreId = fake.StoreId, FolderId = "F" }, CancellationToken.None);
        await Eventually(() => fake.RequestsOf(Ops.ListItems).Any(), "the request to arrive");
        var id = fake.RequestsOf(Ops.ListItems).Single().Id!.Value;
        // Eight parts, 500 ms apart: 4 s in total, well beyond the 3 s limit, but never silent for anywhere near that
        // long. The gap leaves 2.5 s of slack for a machine that is busy with other things.
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(500);
            process.Emit(OutlookProtocol.Success(id, new ListItemsResult { Items = [new ItemFlagsDto { Id = $"I{i}" }] }, more: true));
        }
        process.Emit(OutlookProtocol.Success(id, new ListItemsResult { Epoch = "e" }));

        var result = await task;
        Assert.Equal(8, result.Items.Count);
        Assert.True(result.Complete);
        Assert.True(DateTime.UtcNow - started > limit, "the listing did not outlast the limit, so the test proved nothing");
    }

    [Theory]
    [InlineData(400, "400 ms")]
    [InlineData(999, "999 ms")]
    [InlineData(1000, "1 s")]
    [InlineData(2500, "2.5 s")]
    [InlineData(90_000, "90 s")]
    [InlineData(300_000, "300 s")]
    public void A_time_limit_is_worded_as_it_was_set_never_rounded_to_nothing(int milliseconds, string expected)
    {
        Assert.Equal(expected, OutlookHelperClient.Describe(TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public async Task The_timeout_message_states_a_sub_second_limit_in_milliseconds()
    {
        var fake = new FakeHelper { Behave = r => r.Op == Ops.ListFolders ? Behaviour.Drop : Behaviour.Answer };
        await using var client = new OutlookHelperClient(fake, FastOptions());
        await client.PingAsync(CancellationToken.None);   // the helper is up; only the next request has the short limit

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            client.RequestAsync<ListFoldersResult>(Ops.ListFolders, new StoreArgs { StoreId = fake.StoreId }, TimeSpan.FromMilliseconds(400), CancellationToken.None));

        Assert.Contains("did not answer 'listFolders' within 400 ms", ex.Message);
        Assert.DoesNotContain("within 0 s", ex.Message);
    }

    [Fact]
    public async Task A_late_answer_after_a_timeout_is_ignored()
    {
        var fake = new FakeHelper { Delay = r => r.Op == Ops.ListProfilesAndStores ? TimeSpan.FromMilliseconds(2500) : TimeSpan.Zero };
        await using var client = new OutlookHelperClient(fake, FastOptions(requestTimeout: TimeSpan.FromMilliseconds(1000)));

        await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.ListProfilesAndStoresAsync(CancellationToken.None));
        await Task.Delay(2500); // the stale answer arrives during this wait
        Assert.True((await client.PingAsync(CancellationToken.None)).OutlookRunning);
        Assert.Equal(1, fake.Starts);
    }

    [Fact]
    public async Task A_helper_that_stops_answering_is_replaced()
    {
        var silent = true;
        var fake = new FakeHelper { Behave = r => silent && r.Op == Ops.Ping ? Behaviour.Drop : Behaviour.Answer };
        // Long enough that the replacement helper's answers are never mistaken for silence on a busy build machine.
        await using var client = new OutlookHelperClient(fake, FastOptions(requestTimeout: TimeSpan.FromMilliseconds(1000), timeoutsBeforeRestart: 2));
        var events = new ConcurrentQueue<string>();
        client.Event += e => events.Enqueue(e.Name);

        await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None));
        var first = fake.Current!;
        Assert.False(first.Killed);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None));
        await Eventually(() => first.Killed, "the unresponsive helper to be killed");

        silent = false;
        var ping = await AfterBackoff(() => client.PingAsync(CancellationToken.None));
        Assert.True(ping.OutlookRunning);
        Assert.Equal(2, fake.Starts);
        Assert.Contains(HelperEvent.HelperStopped, events);
        Assert.Contains(HelperEvent.HelperRestarted, events);
    }

    [Fact]
    public async Task A_crash_fails_everything_waiting_and_the_next_request_restarts_the_helper()
    {
        var fake = new FakeHelper { Behave = r => r.Op == Ops.ListFolders ? Behaviour.Drop : Behaviour.Answer };
        // The backoff is the window in which the refusal below must happen; it has to outlast a slow machine.
        var backoff = TimeSpan.FromSeconds(4);
        await using var client = new OutlookHelperClient(fake, FastOptions(backoff: backoff) with { RestartBackoffMax = backoff });
        var events = new ConcurrentQueue<string>();
        client.Event += e => events.Enqueue(e.Name);

        var waiting = Enumerable.Range(0, 5).Select(_ => client.ListFoldersAsync(new StoreArgs { StoreId = fake.StoreId }, CancellationToken.None)).ToArray();
        await Eventually(() => fake.RequestsOf(Ops.ListFolders).Count() == 5, "all requests to reach the helper");
        fake.Current!.Crash();

        foreach (var task in waiting)
        {
            var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => task);
            Assert.Contains("stopped", ex.Message);
        }
        await Eventually(() => events.Contains(HelperEvent.HelperStopped), "the stop to be announced");

        // Inside the backoff window the caller is refused at once instead of being parked.
        var started = DateTime.UtcNow;
        var refused = await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None));
        Assert.Contains("restarted", refused.Message);
        Assert.True(DateTime.UtcNow - started < backoff / 2, "the caller was parked instead of being refused at once");
        Assert.Equal(1, fake.Starts);

        fake.Behave = null;
        var folders = await AfterBackoff(() => client.ListFoldersAsync(new StoreArgs { StoreId = fake.StoreId }, CancellationToken.None));
        Assert.NotNull(folders);
        Assert.Equal(2, fake.Starts);
        Assert.Equal(2, client.StartCount);
        await Eventually(() => events.Contains(HelperEvent.HelperRestarted), "the restart to be announced");
    }

    [Fact]
    public async Task Repeated_crashes_lengthen_the_backoff_and_a_healthy_run_resets_it()
    {
        var clock = new ManualClock();
        var fake = new FakeHelper { Behave = r => r.Op == Ops.Ping ? Behaviour.Crash : Behaviour.Answer };
        var options = FastOptions() with { Time = clock, RestartBackoffInitial = TimeSpan.FromSeconds(10), RestartBackoffMax = TimeSpan.FromSeconds(60), HealthyAfter = TimeSpan.FromMinutes(1) };
        await using var client = new OutlookHelperClient(fake, options);

        async Task<string> CrashAndReadRefusal()
        {
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None)); // the helper dies on ping
            return (await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.ListProfilesAndStoresAsync(CancellationToken.None))).Message;
        }

        Assert.Contains("restarted in 10 s", await CrashAndReadRefusal());
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Contains("restarted in 20 s", await CrashAndReadRefusal());
        clock.Advance(TimeSpan.FromSeconds(21));
        Assert.Contains("restarted in 40 s", await CrashAndReadRefusal());
        clock.Advance(TimeSpan.FromSeconds(41));
        Assert.Contains("restarted in 60 s", await CrashAndReadRefusal()); // capped
        Assert.Equal(4, fake.Starts);

        // A helper that ran well for a while and then crashes is not punished for its predecessors.
        clock.Advance(TimeSpan.FromSeconds(61));
        await client.ListProfilesAndStoresAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Contains("restarted in 10 s", await CrashAndReadRefusal());
    }

    [Theory]
    [InlineData(ErrorCodes.OutlookNotRunning, typeof(ProviderUnavailableException), ErrorClass.Unavailable)]
    [InlineData(ErrorCodes.StoreUnavailable, typeof(ProviderUnavailableException), ErrorClass.Unavailable)]
    [InlineData(ErrorCodes.FolderNotFound, typeof(ProviderUnavailableException), ErrorClass.Unavailable)]
    [InlineData(ErrorCodes.ProfileChanged, typeof(ProviderUnavailableException), ErrorClass.Unavailable)]
    [InlineData(ErrorCodes.NewOutlookUnsupported, typeof(ProviderUnavailableException), ErrorClass.Unavailable)]
    [InlineData(ErrorCodes.OutlookBusy, typeof(ProviderUnavailableException), ErrorClass.Unavailable)]
    [InlineData(ErrorCodes.SecurityPromptDenied, typeof(UnauthorizedAccessException), ErrorClass.Permission)]
    [InlineData(ErrorCodes.BodyNotAvailable, typeof(OutlookBodyNotAvailableException), ErrorClass.Transient)]
    [InlineData(ErrorCodes.Internal, typeof(OutlookHelperException), ErrorClass.Transient)]
    [InlineData("some-code-from-a-newer-helper", typeof(OutlookHelperException), ErrorClass.Transient)]
    public async Task Error_codes_become_the_exceptions_the_engine_understands(string code, Type expected, string errorClass)
    {
        var fake = new FakeHelper();
        fake.FailWith[Ops.ListFolders] = code;
        await using var client = new OutlookHelperClient(fake, FastOptions());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.ListFoldersAsync(new StoreArgs { StoreId = fake.StoreId }, CancellationToken.None));

        Assert.IsType(expected, ex);
        Assert.Equal(errorClass, ErrorClass.Classify(ex));
        Assert.Equal(code, OutlookHelperClient.ErrorCodeOf(ex));
        Assert.Equal($"synthetic {code}", ex.Message);
        Assert.Equal(1, fake.Starts); // an error answer is not a crash
    }

    [Fact]
    public async Task Item_not_found_is_a_null_fetch_result_not_an_error()
    {
        var fake = new FakeHelper();
        fake.Items["F"] = [];
        await using var client = new OutlookHelperClient(fake, FastOptions());
        var path = Path.Combine(Path.GetTempPath(), $"mb-test-{Guid.NewGuid():N}.eml");

        var result = await client.FetchMimeAsync(new FetchMimeArgs { StoreId = fake.StoreId, FolderId = "F", ItemId = "GONE", OutFile = path }, CancellationToken.None);

        Assert.Null(result);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_helper_speaking_another_protocol_version_is_refused()
    {
        var fake = new FakeHelper { ProtocolVersion = OutlookProtocol.Version + 1 };
        await using var client = new OutlookHelperClient(fake, FastOptions());

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None));

        Assert.Contains("protocol version", ex.Message);
        await Eventually(() => fake.Current!.Killed, "the incompatible helper to be stopped");
    }

    [Fact]
    public async Task A_helper_that_cannot_be_started_is_reported_as_unavailable()
    {
        var fake = new FakeHelper { FailToStart = true };
        await using var client = new OutlookHelperClient(fake, FastOptions());

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None));
        Assert.Contains("could not be started", ex.Message);

        fake.FailToStart = false;
        Assert.True((await AfterBackoff(() => client.PingAsync(CancellationToken.None))).OutlookRunning);
    }

    [Fact]
    public async Task The_real_launcher_reports_a_missing_executable()
    {
        await using var client = new OutlookHelperClient(new ProcessHelperLauncher(Path.Combine(Path.GetTempPath(), "no-such-dir", OutlookEnvironment.HelperFileName)), FastOptions());
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => client.PingAsync(CancellationToken.None));
        Assert.IsType<FileNotFoundException>(ex.InnerException);
    }

    [Fact]
    public async Task Cancellation_releases_the_caller_promptly_and_does_not_harm_the_helper()
    {
        var fake = new FakeHelper { Behave = r => r.Op == Ops.ListFolders ? Behaviour.Drop : Behaviour.Answer };
        await using var client = new OutlookHelperClient(fake, FastOptions(requestTimeout: TimeSpan.FromSeconds(30)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListFoldersAsync(new StoreArgs { StoreId = fake.StoreId }, cts.Token));

        Assert.True((DateTime.UtcNow - started).TotalSeconds < 20);   // far below the 30 s limit: it was the cancellation that released the caller
        Assert.True((await client.PingAsync(CancellationToken.None)).OutlookRunning);
        Assert.Equal(1, fake.Starts);
    }

    [Fact]
    public async Task Garbage_on_the_helper_output_is_ignored()
    {
        var fake = new FakeHelper();
        var log = new ConcurrentQueue<string>();
        await using var client = new OutlookHelperClient(fake, FastOptions() with { Log = log.Enqueue });
        await client.PingAsync(CancellationToken.None);

        fake.Current!.WriteRaw("this is not json");
        fake.Current.WriteRaw("{\"v\":1,\"id\":999999,\"ok\":true}"); // an answer nobody is waiting for
        fake.Current.WriteRaw("");

        Assert.True((await client.PingAsync(CancellationToken.None)).OutlookRunning);
        Assert.Contains(log, l => l.Contains("malformed"));
    }

    [Fact]
    public async Task Events_are_surfaced_and_update_the_known_outlook_state()
    {
        var fake = new FakeHelper();
        await using var client = new OutlookHelperClient(fake, FastOptions());
        var seen = new ConcurrentQueue<HelperEvent>();
        client.Event += seen.Enqueue;
        client.Event += _ => throw new InvalidOperationException("a broken listener must not stop the others or the read loop");
        await client.PingAsync(CancellationToken.None);

        fake.Current!.Emit(OutlookProtocol.EventLine(Events.OutlookClosed));
        await Eventually(() => seen.Any(e => e.Name == Events.OutlookClosed), "outlookClosed");
        Assert.False(client.LastHello!.OutlookRunning);

        fake.Current.Emit(OutlookProtocol.EventLine(Events.OutlookAvailable, new OutlookAvailableData { ProfileName = "Second" }));
        await Eventually(() => seen.Any(e => e.Name == Events.OutlookAvailable), "outlookAvailable");
        Assert.True(client.LastHello.OutlookRunning);
        Assert.Equal("Second", client.LastHello.ProfileName);

        fake.Current.Emit(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = "S", FolderId = "F" }));
        await Eventually(() => seen.Any(e => e.Name == Events.ChangeHint), "changeHint");
        var hint = OutlookProtocol.FromElement<ChangeHintData>(seen.Last(e => e.Name == Events.ChangeHint).Data)!;
        Assert.Equal(("S", "F"), (hint.StoreId, hint.FolderId));
        Assert.True((await client.PingAsync(CancellationToken.None)).OutlookRunning);
    }

    [Fact]
    public async Task Disposing_stops_the_helper_and_refuses_further_use()
    {
        var fake = new FakeHelper();
        var client = new OutlookHelperClient(fake, FastOptions());
        await client.PingAsync(CancellationToken.None);

        await client.DisposeAsync();

        Assert.True(fake.Current!.Killed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.PingAsync(CancellationToken.None));
        Assert.Equal(1, fake.Starts);
    }

    [Fact]
    public async Task One_helper_is_shared_by_all_accounts_and_ends_with_the_last_of_them()
    {
        var fake = new FakeHelper();
        var launches = 0;
        var key = "shared-" + Guid.NewGuid();
        IHelperLauncher Launcher() { launches++; return fake; }

        var a = SharedOutlookHelper.Acquire(key, Launcher, FastOptions());
        var b = SharedOutlookHelper.Acquire(key.ToUpperInvariant(), Launcher, FastOptions()); // paths are case-insensitive on Windows
        Assert.Same(a.Client, b.Client);
        Assert.Equal(1, launches);

        await a.Client.PingAsync(CancellationToken.None);
        await a.DisposeAsync();
        await a.DisposeAsync(); // releasing twice must not release someone else's share
        Assert.False(fake.Current!.Killed);
        Assert.True((await b.Client.PingAsync(CancellationToken.None)).OutlookRunning);

        await b.DisposeAsync();
        Assert.True(fake.Current.Killed);

        var c = SharedOutlookHelper.Acquire(key, Launcher, FastOptions());
        Assert.NotSame(a.Client, c.Client);
        await c.DisposeAsync();
    }

    [Fact]
    public void Map_error_keeps_the_helper_code_reachable()
    {
        var ex = OutlookHelperClient.MapError(ErrorCodes.StoreUnavailable, "closed");
        Assert.Equal(ErrorCodes.StoreUnavailable, OutlookHelperClient.ErrorCodeOf(ex));
        Assert.Null(OutlookHelperClient.ErrorCodeOf(new InvalidOperationException()));
        Assert.Null(OutlookHelperClient.ErrorCodeOf(null));
        _ = JsonSerializer.Serialize(new HelperEvent("x", null)); // events are plain data
    }
}
