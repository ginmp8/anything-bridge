using System.ComponentModel;
using System.Diagnostics;

namespace AnythingBridge;

internal static class ProcessTreeStopper
{
    // Task.WhenAll waits for every sibling even when one pipe faults. A descendant
    // can retain another pipe after the leader exits, so use the cancellation
    // deadline as an independent bound and surface the first completed fault.
    internal static async Task WaitForCompletionAsync(CancellationToken cancellationToken, params Task[] tasks)
    {
        var pending = tasks.ToList();
        try
        {
            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var finished = await Task.WhenAny(pending).WaitAsync(cancellationToken);
                pending.Remove(finished);
                await finished;
            }
        }
        finally
        {
            // Observe faults from operations that outlive this bounded wait.
            // The runner still owns disposal and best-effort tree cleanup.
            foreach (var task in pending)
                _ = task.ContinueWith(static completed => { _ = completed.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    internal static void TryKill(Process process)
    {
        try
        {
            // Process.Start exposes no durable descendant-ownership handle. After the
            // root exits, PID discovery can cross into reused or unrelated processes.
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or
                                          NotSupportedException or ObjectDisposedException)
        {
            // The process may exit while cancellation or output-limit handling stops its tree.
        }
    }
}
