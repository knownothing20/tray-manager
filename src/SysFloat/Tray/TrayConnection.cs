using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SysFloat.Tray
{
    // One endpoint per icon. The owner controls visibility and restores its icon when the lease ends.
    public sealed class TrayAdapter : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly NotifyIcon icon;
        private readonly Func<bool> activate, menu;
        private readonly SynchronizationContext ui;
        private readonly string pipeName;
        private NamedPipeServerStream server;

        public TrayAdapter(string endpoint, NotifyIcon icon, Func<bool> activate, Func<bool> menu)
        {
            pipeName = TrayConnection.MakePipeName(endpoint);
            this.icon = icon ?? throw new ArgumentNullException(nameof(icon));
            this.activate = activate;
            this.menu = menu;
            ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext ??
                throw new InvalidOperationException("Create an adapter on the running WinForms UI thread.");
            _ = Listen();
        }

        private async Task Listen()
        {
            var cancellation = stop.Token;
            while (!cancellation.IsCancellationRequested)
            {
                bool? original = null;
                try
                {
                    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    server = pipe;
                    cancellation.ThrowIfCancellationRequested();
                    await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                    while (true)
                    {
                        int command = await TrayConnection.ReadByte(pipe, cancellation).ConfigureAwait(false);
                        if (command < 0) break;
                        bool success = await OnUi(() =>
                        {
                            if (stop.IsCancellationRequested) return false;
                            switch (command)
                            {
                                case 1:
                                    original ??= icon.Visible;
                                    if (original == false) return false;
                                    icon.Visible = false;
                                    return !icon.Visible;
                                case 2:
                                    if (original != true) return false;
                                    icon.Visible = true;
                                    original = null;
                                    return icon.Visible;
                                case 3: return activate?.Invoke() == true;
                                case 4: return menu?.Invoke() == true;
                                case 5: return icon.Visible;
                                default: return false;
                            }
                        }).ConfigureAwait(false);
                        await pipe.WriteAsync(new[] { success ? (byte)1 : (byte)0 }, 0, 1, cancellation).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException ||
                    ex is OperationCanceledException || ex is UnauthorizedAccessException) { }
                finally
                {
                    server = null;
                    if (original == true)
                        await OnUi(() => { icon.Visible = true; return true; }).ConfigureAwait(false);
                }
                if (!cancellation.IsCancellationRequested)
                    await Task.Delay(100).ConfigureAwait(false);
            }
        }

        private Task<bool> OnUi(Func<bool> action)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                ui.Post(_ =>
                {
                    try { completion.TrySetResult(action()); }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException)
                    {
                        completion.TrySetResult(false);
                    }
                }, null);
            }
            catch (InvalidOperationException) { completion.TrySetResult(false); }
            return completion.Task;
        }

        public void Dispose()
        {
            stop.Cancel();
            server?.Dispose();
        }
    }

    internal sealed class TrayConnection : IDisposable
    {
        private readonly NamedPipeClientStream pipe;
        private readonly SemaphoreSlim gate = new(1);
        public string Endpoint { get; }
        public bool Hidden { get; private set; }
        public bool Connected { get; private set; } = true;

        private TrayConnection(string endpoint, NamedPipeClientStream pipe) { Endpoint = endpoint; this.pipe = pipe; }

        public static string MakePipeName(string endpoint)
        {
            if (endpoint == null || !Regex.IsMatch(endpoint, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z"))
                throw new ArgumentException("Invalid adapter name.");
            return "tray-manager.v1." + endpoint.ToLowerInvariant();
        }

        public static async Task<TrayConnection> Connect(string endpoint)
        {
            var pipe = new NamedPipeClientStream(".", MakePipeName(endpoint), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(1200);
                return new TrayConnection(endpoint, pipe);
            }
            catch { pipe.Dispose(); throw; }
        }

        public async Task<bool> Send(byte command)
        {
            if (!await gate.WaitAsync(0)) return false;
            try
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await pipe.WriteAsync(new[] { command }, 0, 1, stop.Token);
                bool ok = await ReadByte(pipe, stop.Token) switch
                {
                    0 => false,
                    1 => true,
                    _ => throw new IOException("Adapter disconnected.")
                };
                if (ok && command == 1) Hidden = true;
                if (ok && command == 2) Hidden = false;
                return ok;
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException)
            {
                Dispose();
                return false;
            }
            finally { gate.Release(); }
        }

        internal static async Task<int> ReadByte(Stream stream, CancellationToken stop)
        {
            byte[] data = new byte[1];
            return await stream.ReadAsync(data, 0, 1, stop).ConfigureAwait(false) == 1 ? data[0] : -1;
        }

        public void Dispose()
        {
            Connected = false;
            Hidden = false;
            pipe.Dispose();
        }
    }
}
