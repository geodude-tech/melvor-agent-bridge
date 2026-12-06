using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace MelvorAgentBridge;

/// <summary>
/// Runs jobs on Godot's main thread (SceneTree.ProcessFrame). Callers on other threads wait with a timeout.
/// Reads: bounded queue, a few per frame, failed fast while the tree is paused (offline progress).
/// Writes: their own queue, at most ONE per frame, held (not run, not dropped) while the game computes offline
/// progress. A write that is still queued when its caller gives up is cancelled and never runs later.
/// </summary>
public static class FramePump
{
    const int MaxQueued = 16, JobsPerFrame = 4, MaxWritesQueued = 4;
    sealed record Job(Func<byte[]> Work, TaskCompletionSource<byte[]> Done);
    static readonly ConcurrentQueue<Job> Queue = new();
    static int s_count;

    public enum Outcome { Ok, Busy, Timeout, Paused, Failed }

    public static (Outcome, byte[]?) Run(Func<byte[]> work, int timeoutMs)
    {
        if (Interlocked.Increment(ref s_count) > MaxQueued) { Interlocked.Decrement(ref s_count); return (Outcome.Busy, null); }
        var job = new Job(work, new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously));
        Queue.Enqueue(job);
        try
        {
            if (!job.Done.Task.Wait(timeoutMs)) return (Outcome.Timeout, null);
            return (Outcome.Ok, job.Done.Task.Result);
        }
        catch (AggregateException a) when (a.InnerException is PausedException) { return (Outcome.Paused, null); }
        catch (Exception e) { Log.Write("read job failed: " + (e.InnerException ?? e).Message); return (Outcome.Failed, null); }
    }

    sealed class PausedException : Exception { }

    /// <summary>Called on the main thread every frame. Never throws.</summary>
    public static void Pump(bool paused)
    {
        for (int i = 0; i < JobsPerFrame && Queue.TryDequeue(out Job? job); i++)
        {
            Interlocked.Decrement(ref s_count);
            if (paused) { job.Done.TrySetException(new PausedException()); continue; }
            try { job.Done.TrySetResult(job.Work()); }
            catch (Exception e) { job.Done.TrySetException(e); }
        }
    }

    // ---------------------------------------------------------------- writes
    // State: 0 queued, 1 running (or done), 2 cancelled by the caller's timeout. Only one of "run" and "cancel"
    // can win the compare-exchange, so a cancelled write can never run afterwards.
    sealed class WriteJob
    {
        public required Func<byte[]> Work;
        public readonly TaskCompletionSource<byte[]> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int State;
    }
    static readonly ConcurrentQueue<WriteJob> Writes = new();
    static int s_writes;
    /// <summary>Frames in which a write ran (tests use it to check the one-per-frame rule).</summary>
    public static long WritesRun;

    /// <summary>
    /// Queues one write. Outcome.Ok with its answer; Busy when too many are queued; Paused when it timed out while
    /// the game was computing offline progress (cancelled, never applied); Timeout when it timed out otherwise
    /// (cancelled, never applied).
    /// </summary>
    public static (Outcome, byte[]?) RunWrite(Func<byte[]> work, int timeoutMs, Func<bool> pausedNow)
    {
        if (Interlocked.Increment(ref s_writes) > MaxWritesQueued) { Interlocked.Decrement(ref s_writes); return (Outcome.Busy, null); }
        var job = new WriteJob { Work = work };
        Writes.Enqueue(job);
        try
        {
            if (job.Done.Task.Wait(timeoutMs)) return (Outcome.Ok, job.Done.Task.Result);
            if (Interlocked.CompareExchange(ref job.State, 2, 0) == 0) return (pausedNow() ? Outcome.Paused : Outcome.Timeout, null);
            // It started on the main thread just now: it will finish within the frame, so wait for its answer.
            return job.Done.Task.Wait(10_000) ? (Outcome.Ok, job.Done.Task.Result) : (Outcome.Failed, null);
        }
        catch (Exception e) { Log.Write("write job failed: " + (e.InnerException ?? e).Message); return (Outcome.Failed, null); }
    }

    /// <summary>Main thread, every frame. Runs at most one write, and none while paused. Never throws.</summary>
    public static void PumpWrites(bool paused)
    {
        if (paused) return;   // held in the queue until offline progress is done (or the caller gives up)
        while (Writes.TryDequeue(out WriteJob? job))
        {
            Interlocked.Decrement(ref s_writes);
            if (Interlocked.CompareExchange(ref job.State, 1, 0) != 0) continue;   // cancelled: skip it, look for the next
            Interlocked.Increment(ref WritesRun);
            try { job.Done.TrySetResult(job.Work()); }
            catch (Exception e) { job.Done.TrySetException(e); }
            return;   // one write per frame
        }
    }
}
