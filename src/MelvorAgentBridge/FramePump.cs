using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace MelvorAgentBridge;

/// <summary>
/// Runs read jobs on Godot's main thread (SceneTree.ProcessFrame). Callers on other threads wait with a timeout.
/// Bounded queue, a few jobs per frame, nothing while the tree is paused (the game computes offline progress then).
/// </summary>
public static class FramePump
{
    const int MaxQueued = 16, JobsPerFrame = 4;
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
}
