using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using TheConnectorApp;
using TheConnectorApp.Services;

namespace TheConnectorApp.Tests.Services;

public class CsvRefreshServiceTests
{
    // Drives Tick() directly (no real timer) with controllable seams.
    private sealed class Harness
    {
        public CsvSignature? Stat;                       // what StatFile returns
        public List<TailEntry> Parsed = new();           // what LoadCsv returns
        public bool ParseThrows;
        public bool ResolveThrows;
        public bool StatThrows;
        public bool PostThrows;
        public Action? OnLoadCsv;
        public int ResolveCalls;
        public int StatCalls;
        public string? LastStatPath;
        public int ParseCalls;
        public int ApplyCalls;
        public bool ApplyResult = true;                  // false = deferred (dropdown open)
        public List<TailEntry>? LastAppliedList;
        public Action? PendingPost;                      // captured when PostSynchronously=false
        public bool PostSynchronously = true;
        public bool PostAccepts = true;                  // false = simulate a rejected post (review P2)

        public CsvRefreshService Build() => new(new CsvRefreshServiceOptions
        {
            ResolvePath = () =>
            {
                ResolveCalls++;
                return ResolveThrows
                    ? throw new IOException("resolve failed")
                    : @"C:\fake\aircraft_ip_report.csv";
            },
            StatFile = path =>
            {
                StatCalls++;
                LastStatPath = path;
                return StatThrows
                    ? throw new IOException("stat failed")
                    : Stat;
            },
            LoadCsv = _ =>
            {
                ParseCalls++;
                OnLoadCsv?.Invoke();
                return ParseThrows
                    ? throw new IOException("torn file")
                    : new List<TailEntry>(Parsed);
            },
            PostToUi = a =>
            {
                if (PostThrows) throw new InvalidOperationException("post failed");
                if (!PostAccepts) return false;          // rejected — nothing queued
                if (PostSynchronously) a(); else PendingPost = a;
                return true;
            },
            ApplyOnUi = list => { ApplyCalls++; LastAppliedList = list; return ApplyResult; },
        });

        public static CsvSignature Sig(int stamp) =>
            new(@"C:\fake\aircraft_ip_report.csv",
                new DateTime(2026, 6, 9, 8, 0, 0, DateTimeKind.Utc).AddMinutes(stamp), 100 + stamp);

        public static TailEntry Entry(string tail = "N123AB") =>
            new(tail, "SN-1", "10.0.0.1", "Some Category");
    }

    [Fact]
    public void DefaultStat_ExistingFileReturnsIdentity_MissingFileReturnsNull()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-csv-stat-");
        try
        {
            var path = Path.Combine(tempRoot.FullName, "aircraft_ip_report.csv");
            File.WriteAllText(path, "123456789");

            var signature = CsvRefreshServiceOptions.DefaultStat(path);

            Assert.NotNull(signature);
            Assert.Equal(path, signature.Value.Path);
            Assert.Equal(9, signature.Value.Length);
            Assert.Equal(File.GetLastWriteTimeUtc(path), signature.Value.LastWriteUtc);
            Assert.Null(CsvRefreshServiceOptions.DefaultStat(Path.Combine(tempRoot.FullName, "missing.csv")));
            Assert.Null(CsvRefreshServiceOptions.DefaultStat(null!));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void StatCurrent_ResolveOrStatThrows_ReturnsNull()
    {
        var h = new Harness { ResolveThrows = true };
        using var svc = h.Build();

        Assert.Null(svc.StatCurrent());
        Assert.Equal(1, h.ResolveCalls);
        Assert.Equal(0, h.StatCalls);
        Assert.Null(h.LastStatPath);

        h.ResolveThrows = false;
        h.StatThrows = true;
        Assert.Null(svc.StatCurrent());
        Assert.Equal(2, h.ResolveCalls);
        Assert.Equal(1, h.StatCalls);
        Assert.Equal(@"C:\fake\aircraft_ip_report.csv", h.LastStatPath);
    }

    [Fact]
    public void Tick_NoChange_DoesNotApply()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true); // pre-load stamp = Sig(0)
        svc.Tick();
        Assert.Equal(0, h.ApplyCalls);
        Assert.Equal(0, h.ParseCalls); // unchanged signature short-circuits BEFORE the parse
    }

    [Fact]
    public void Tick_SignatureChanged_AppliesOnce_ThenIdle()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1); // file changed
        svc.Tick();
        Assert.Equal(1, h.ApplyCalls);
        svc.Tick();              // signature now applied → idle
        Assert.Equal(1, h.ApplyCalls);
    }

    [Fact]
    public void Tick_StatFails_KeepsLastList_NoApply()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = null; // share down
        svc.Tick();
        Assert.Equal(0, h.ApplyCalls);
    }

    [Fact]
    public void Tick_ParseThrows_NoApply_RetriesNextTick()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        h.ParseThrows = true;
        svc.Tick(); // torn mid-write → silent skip, signature NOT advanced
        Assert.Equal(0, h.ApplyCalls);
        h.ParseThrows = false;
        svc.Tick(); // same changed signature still pending → applies now
        Assert.Equal(1, h.ApplyCalls);
    }

    // Review C1: a 0-byte/header-only file parses to EMPTY without throwing —
    // must not wipe a previously non-empty list, must not burn the signature.
    [Fact]
    public void Tick_EmptyParse_WithNonEmptyBaseline_DoesNotApply_DoesNotAdvance()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        h.Parsed.Clear(); // transient empty (torn write)
        svc.Tick();
        Assert.Equal(0, h.ApplyCalls);
        h.Stat = Harness.Sig(2);
        h.Parsed.Add(Harness.Entry()); // file settles
        svc.Tick();
        Assert.Equal(1, h.ApplyCalls); // recovery applied
    }

    [Fact]
    public void Tick_EmptyParse_WithEmptyBaseline_Applies()
    {
        // A genuinely empty fleet from startup is legitimate — only the
        // "was non-empty before" case is suspect.
        var h = new Harness { Stat = Harness.Sig(0) };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: false);
        h.Stat = Harness.Sig(1);
        svc.Tick();
        Assert.Equal(1, h.ApplyCalls);
    }

    [Fact]
    public void NotifyApplied_PreventsPollReapply()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);          // file changed...
        svc.NotifyApplied(Harness.Sig(1), appliedListNonEmpty: true); // ...but manual ↻ already applied it (pre-reload stamp)
        svc.Tick();
        Assert.Equal(0, h.ApplyCalls);    // poll sees the published signature → idle
    }

    // Review m5: a queued poll apply must lose to a manual ↻ that lands first.
    [Fact]
    public void QueuedApply_AfterNotifyApplied_IsDropped()
    {
        var h = new Harness
        {
            Stat = Harness.Sig(0),
            Parsed = { Harness.Entry() },
            PostSynchronously = false, // capture the apply instead of running it
        };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        svc.Tick();                        // parse done, apply queued
        Assert.NotNull(h.PendingPost);
        svc.NotifyApplied(Harness.Sig(1), appliedListNonEmpty: true); // manual ↻ wins the race
        h.PendingPost!();                  // the stale queued apply now lands...
        Assert.Equal(0, h.ApplyCalls);     // ...and is dropped by the version check
    }

    [Fact]
    public void Apply_Deferred_RetriesNextTick()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        h.ApplyResult = false; // dropdown open → defer
        svc.Tick();
        Assert.Equal(1, h.ApplyCalls);
        h.ApplyResult = true;
        svc.Tick();            // signature still unpublished → retried
        Assert.Equal(2, h.ApplyCalls);
    }

    [Fact]
    public void Tick_AfterDispose_DoesNothing()
    {
        var h = new Harness { Stat = Harness.Sig(0), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        svc.Dispose();
        svc.Tick();
        Assert.Equal(0, h.ApplyCalls);
    }

    // Review P2: the manual ↻ publishes the stamp taken BEFORE its parse — if
    // the file changes mid-reload, the poll must still pick up the newer state.
    [Fact]
    public void NotifyApplied_PreReloadStamp_PollSeesMidReloadChange()
    {
        var h = new Harness { Stat = Harness.Sig(2), Parsed = { Harness.Entry() } };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        // Manual ↻ stamped Sig(1) before its parse; the file moved to Sig(2)
        // mid-reload, so the UI shows the Sig(1)-era parse.
        svc.NotifyApplied(Harness.Sig(1), appliedListNonEmpty: true);
        svc.Tick(); // poll stats Sig(2) != published Sig(1) → re-applies the newer file
        Assert.Equal(1, h.ApplyCalls);
    }

    // Review P2: at most one queued apply — a change landing while an apply is
    // queued is picked up by the NEXT tick, never dropped permanently.
    [Fact]
    public void SecondTick_WhileApplyPending_Blocked_ThenNextTickAppliesNewest()
    {
        var h = new Harness
        {
            Stat = Harness.Sig(0),
            Parsed = { Harness.Entry() },
            PostSynchronously = false, // hold the apply in the queue
        };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        svc.Tick();                        // parse #1, apply queued
        Assert.Equal(1, h.ParseCalls);
        h.Stat = Harness.Sig(2);           // file changes again while apply #1 is queued
        svc.Tick();                        // blocked by _applyPending — no second parse/queue
        Assert.Equal(1, h.ParseCalls);
        h.PendingPost!();                  // apply #1 lands (Sig 1 data)
        Assert.Equal(1, h.ApplyCalls);
        h.PostSynchronously = true;
        svc.Tick();                        // next tick sees Sig(2) → applies the newest
        Assert.Equal(2, h.ParseCalls);
        Assert.Equal(2, h.ApplyCalls);
    }

    [Fact(Timeout = 10_000)]
    public async Task Tick_WhileAnotherTickIsParsing_DoesNotOverlap()
    {
        var parseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseParse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = new Harness
        {
            Stat = Harness.Sig(1),
            Parsed = { Harness.Entry() },
            OnLoadCsv = () =>
            {
                parseEntered.TrySetResult();
                releaseParse.Task.GetAwaiter().GetResult();
            },
        };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);

        var firstTick = Task.Run(svc.Tick);
        Task? secondTick = null;
        try
        {
            await parseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            secondTick = Task.Run(svc.Tick);
            await secondTick.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, h.ResolveCalls);
            Assert.Equal(1, h.StatCalls);
            Assert.Equal(1, h.ParseCalls);

            releaseParse.TrySetResult();
            await firstTick.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, h.ApplyCalls);
        }
        finally
        {
            releaseParse.TrySetResult();
            try { await firstTick.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* Preserve the primary test failure. */ }
            if (secondTick is not null)
            {
                try { await secondTick.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    // Review P2 round 2: a rejected post (ui gone / context dead) must clear
    // _applyPending so the poll retries instead of wedging forever.
    [Fact]
    public void PostRejected_ClearsPending_RetriesNextTick()
    {
        var h = new Harness
        {
            Stat = Harness.Sig(0),
            Parsed = { Harness.Entry() },
            PostAccepts = false, // simulate a post that silently queues nothing
        };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);
        svc.Tick();                 // post rejected — pending must be re-opened
        Assert.Equal(0, h.ApplyCalls);
        h.PostAccepts = true;
        svc.Tick();                 // pipeline open again → applies
        Assert.Equal(1, h.ApplyCalls);
    }

    [Fact]
    public void PostThrows_ClearsPending_RetriesNextTick()
    {
        var h = new Harness
        {
            Stat = Harness.Sig(0),
            Parsed = { Harness.Entry() },
            PostThrows = true,
        };
        using var svc = h.Build();
        svc.SeedBaseline(Harness.Sig(0), currentListNonEmpty: true);
        h.Stat = Harness.Sig(1);

        var error = Record.Exception(svc.Tick);

        Assert.Null(error);
        Assert.Equal(0, h.ApplyCalls);
        Assert.Equal(1, h.ParseCalls);

        h.PostThrows = false;
        svc.Tick();

        Assert.Equal(1, h.ApplyCalls);
        Assert.Equal(2, h.ParseCalls);
    }
}
