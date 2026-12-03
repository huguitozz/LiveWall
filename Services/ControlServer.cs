using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LiveWall.Models;

namespace LiveWall.Services;

/// <summary>
/// Proceso de fondo: atiende a la ventana de ajustes (otro proceso) por una tubería con nombre. Las órdenes se ejecutan en
/// el hilo principal (el del gestor) y los eventos del gestor se reenvían a la ventana. Solo admite al usuario actual.
/// </summary>
public sealed class ControlServer : IDisposable
{
    private readonly WallpaperManager _m;
    private readonly AppSettings _s;
    private readonly Dispatcher _dispatcher;
    private readonly Action _afterAdopt;
    private readonly Action _exit;
    private volatile bool _stop;
    private volatile Session? _current;
    private Thread? _thread;

    public ControlServer(WallpaperManager manager, AppSettings settings, Action afterAdopt, Action exit)
    {
        _m = manager;
        _s = settings;
        _afterAdopt = afterAdopt;
        _exit = exit;
        _dispatcher = Dispatcher.CurrentDispatcher;

        _m.StatusChanged += _ => PushState();
        _m.ErrorOccurred += message => _current?.Send(new IpcMessage { T = "error", S = message });
        _m.LibraryChanged += () => _current?.Send(new IpcMessage { T = "library", D = SettingsService.ToJson(_s) });
    }

    public void Start()
    {
        _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "livewall-control" };
        _thread.Start();
    }

    /// <summary>Avisa a la ventana de que la aplicación se cierra y deja de atender.</summary>
    public void Stop()
    {
        _stop = true;
        var s = _current;
        if (s != null)
        {
            s.Send(new IpcMessage { T = "exit" });
            s.Drain(TimeSpan.FromMilliseconds(500));
        }
    }

    public void Dispose() => Stop();

    private void PushState() => _current?.Send(StateMessage());

    private IpcMessage StateMessage() =>
        new() { T = "state", S = _m.Status, A = _m.HasWallpaper, B = _m.ManualPause };

    private void AcceptLoop()
    {
        while (!_stop)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                // Asynchronous: con una tubería síncrona, una lectura pendiente bloquea las escrituras por el mismo canal
                // (Windows serializa la E/S) y el servidor nunca llegaría a contestar a la ventana.
                pipe = new NamedPipeServerStream(IpcNames.Pipe, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                pipe.WaitForConnection();
                Serve(pipe);
            }
            catch (Exception ex)
            {
                if (!_stop) Logger.Write("Control: " + ex.Message);
                if (!_stop) Thread.Sleep(500);
            }
            finally
            {
                _current = null;
                try { pipe?.Dispose(); } catch { }
            }
        }
    }

    private void Serve(NamedPipeServerStream pipe)
    {
        var session = new Session(pipe);
        _current = session;
        Logger.Write("Ventana de ajustes conectada.");

        using var reader = new StreamReader(pipe, new UTF8Encoding(false));
        string? line;
        while (!_stop && (line = reader.ReadLine()) != null)
        {
            var msg = IpcMessage.Parse(line);
            if (msg == null) continue;

            if (msg.T == "preview")
            {
                // Puede tardar (lee los datos del vídeo): fuera del hilo principal.
                Task.Run(() =>
                {
                    string? source = null;
                    try { source = _m.GetPreviewSource(msg.S ?? ""); } catch { }
                    session.Send(new IpcMessage { T = "preview", Id = msg.Id, S = source });
                });
                continue;
            }

            _dispatcher.BeginInvoke(new Action(() => Handle(msg, session)));
        }

        Logger.Write("Ventana de ajustes desconectada.");
        session.Close();
    }

    private void Handle(IpcMessage msg, Session session)
    {
        try
        {
            switch (msg.T)
            {
                case "hello":
                    session.Send(new IpcMessage
                    {
                        T = "welcome",
                        D = SettingsService.ToJson(_s),
                        S = _m.Status,
                        A = _m.HasWallpaper,
                        B = _m.ManualPause
                    });
                    return;

                case "settings":
                    var incoming = SettingsService.FromJson(msg.D);
                    if (incoming != null)
                    {
                        _m.AdoptSettings(incoming);
                        _afterAdopt();
                    }
                    break;

                case "apply": _m.Apply(string.IsNullOrEmpty(msg.S) ? null : msg.S); break;
                case "pause": _m.ManualPause = msg.A; break;
                case "rebuild": _m.Rebuild(msg.A); break;
                case "rotate": _m.RotateNow(); break;
                case "refresh": _m.RefreshStatus(); break;
                case "check": _m.CheckSchedule(msg.A); break;
                case "applyset": _m.ApplySettings(); break;
                case "forget":
                    if (!string.IsNullOrEmpty(msg.S)) _m.ForgetVideo(msg.S);
                    break;
                case "exit":
                    _exit();
                    return;
            }

            session.Send(StateMessage());
        }
        catch (Exception ex)
        {
            Logger.Write($"Control: error en «{msg.T}»: {ex}");
        }
    }

    /// <summary>Una conexión: los mensajes salientes van por una cola con su propio hilo para no bloquear nunca al gestor.</summary>
    private sealed class Session
    {
        private readonly BlockingCollection<string> _queue = new();
        private readonly Thread _writer;
        private readonly PipeStream _pipe;

        public Session(PipeStream pipe)
        {
            _pipe = pipe;
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "livewall-control-writer" };
            _writer.Start();
        }

        public void Send(IpcMessage message)
        {
            try { _queue.Add(message.ToLine()); }
            catch (InvalidOperationException) { }   // cola ya cerrada
        }

        /// <summary>Espera a que se envíe lo pendiente (como mucho <paramref name="timeout"/>).</summary>
        public void Drain(TimeSpan timeout)
        {
            try { _queue.CompleteAdding(); } catch { }
            _writer.Join(timeout);
        }

        public void Close()
        {
            try { _queue.CompleteAdding(); } catch { }
        }

        private void WriteLoop()
        {
            try
            {
                using var writer = new StreamWriter(_pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = false };
                foreach (var line in _queue.GetConsumingEnumerable())
                {
                    writer.WriteLine(line);
                    writer.Flush();
                }
            }
            catch (Exception)
            {
                // la ventana se cerró: se descarta lo pendiente
            }
        }
    }
}
