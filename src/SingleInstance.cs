using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace T3Watcher;

internal sealed class SingleInstance : IDisposable
{
    private const byte Activate = 1;
    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromSeconds(2);
    private readonly Mutex mutex;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task listener;
    private bool disposed;

    private SingleInstance(Mutex mutex, string pipeName, Action activate)
    {
        this.mutex = mutex;
        listener = ListenAsync(pipeName, activate, stopping.Token);
    }

    // Acquire and release the mutex on the application dispatcher thread.
    internal static SingleInstance? StartOrActivate(string applicationName, Action activate, out Version? running)
    {
        running = null;
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var scope = $"{applicationName}.{identity.User!.Value}.{process.SessionId}";
        var mutex = new Mutex(initiallyOwned: false, @"Local\" + scope);
        if (TryAcquire(mutex)) return new SingleInstance(mutex, scope, activate);

        // When the previous instance exits while we connect, claim the lock and start normally.
        var primary = TryActivateAsync(scope).GetAwaiter().GetResult();
        if (primary == null && TryAcquire(mutex))
            return new SingleInstance(mutex, scope, activate);

        mutex.Dispose();
        if (primary is > 0)
        {
            try
            {
                using var active = Process.GetProcessById((int)primary.Value);
                if (active.MainModule?.FileVersionInfo is { ProductName: "T3Watcher" } info)
                    running = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Version information is optional if the other process exits.
            }
        }
        return null;
    }

    private static bool TryAcquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static async Task<uint?> TryActivateAsync(string pipeName)
    {
        using var timeout = new CancellationTokenSource(ActivationTimeout);
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            // A process launched from Explorer can delegate its foreground activation permission.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint primaryProcess))
                _ = AllowSetForegroundWindow(primaryProcess);
            await pipe.WriteAsync(new byte[] { Activate }, timeout.Token).ConfigureAwait(false);
            var reply = new byte[1];
            return await pipe.ReadAsync(reply, timeout.Token).ConfigureAwait(false) == 1 && reply[0] == Activate
                ? primaryProcess : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task ListenAsync(string pipeName, Action activate, CancellationToken stopping)
    {
        var request = new byte[1];
        var reply = new byte[] { Activate };
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(ActivationTimeout);
                if (await pipe.ReadAsync(request, timeout.Token).ConfigureAwait(false) != 1 || request[0] != Activate)
                    continue;
                stopping.ThrowIfCancellationRequested();
                activate();
                await pipe.WriteAsync(reply, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (!stopping.IsCancellationRequested) await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopping.Cancel();
        try { listener.GetAwaiter().GetResult(); }
        finally
        {
            stopping.Dispose();
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcess);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
