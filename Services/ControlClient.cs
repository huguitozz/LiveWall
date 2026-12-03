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
/// Proceso de la ventana: habla con el proceso de fondo por la tubería y se comporta como el gestor para la ventana.
/// Las órdenes se envían sin esperar respuesta (el estado vuelve en un evento), salvo la previsualización.
/// </summary>
public sealed class ControlClient : IManager, IDisposable
{
    private Dispatcher? _ui;
    private readonly BlockingCollection<string> _out = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string?>> _pending = new();
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private Thread? _writerThread;
    private Thread? _readerThread;
    private int _nextId;
    private volatile bool _closing;
    private bool _manualPause;


    /// <summary>Ajustes recibidos del proceso de fondo al conectar (la misma instancia se actualiza con sus cambios).</summary>
    public AppSettings Settings { get; private set; } = new();

    public string Status { get; private set; } = "";
    public bool HasWallpaper { get; private set; }

    public bool ManualPause
    {
        get => _manualPause;
        set
        {
            _manualPause = value;
            Send(new IpcMessage { T = "pause", A = value });
        }
    }

    public event Action<string>? StatusChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? LibraryChanged;

    /// <summary>El proceso de fondo pidió cerrar la ventana (la aplicación se está cerrando).</summary>
    public event Action? ExitRequested;

    /// <summary>Se perdió la conexión con el proceso de fondo.</summary>
    public event Action? Disconnected;

    // ------------------------------------------------------------------ Conexión

    /// <summary>
    /// Intenta conectar y recibir los ajustes durante <paramref name="timeout"/> (se puede llamar desde cualquier hilo,
    /// antes de que exista la interfaz). Devuelve false si el proceso de fondo no responde. Luego hay que llamar a
    /// <see cref="Start"/>.
    /// </summary>
    public bool Connect(TimeSpan timeout)
    {
        var pipe = new NamedPipeClientStream(".", IpcNames.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect((int)timeout.TotalMilliseconds);
        }
        catch (Exception)
        {
            pipe.Dispose();
            return false;
        }

        try
        {
            var reader = new StreamReader(pipe, new UTF8Encoding(false));
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            writer.WriteLine(new IpcMessage { T = "hello" }.ToLine());

            // El proceso de fondo responde desde su hilo principal; si está ocupado tarda un poco.
            var read = Task.Run(() => reader.ReadLine());
            if (!read.Wait(TimeSpan.FromSeconds(15)) || read.Result == null)
            {
                pipe.Dispose();
                return false;
            }

            var welcome = IpcMessage.Parse(read.Result);
            var settings = welcome == null ? null : SettingsService.FromJson(welcome.D);
            if (welcome == null || welcome.T != "welcome" || settings == null)
            {
                pipe.Dispose();
                return false;
            }

            Settings = settings;
            Status = welcome.S ?? "";
            HasWallpaper = welcome.A;
            _manualPause = welcome.B;
            _pipe = pipe;
            _reader = reader;
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo conectar con el proceso de fondo: " + ex.Message);
            pipe.Dispose();
            return false;
        }

        return true;
    }

    /// <summary>Empieza a enviar y recibir (los mensajes del proceso de fondo se entregan en el hilo de la interfaz).</summary>
    public void Start(Dispatcher ui)
    {
        _ui = ui;
        _writerThread = new Thread(WriteLoop) { IsBackground = true, Name = "livewall-client-writer" };
        _writerThread.Start();
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "livewall-client-reader" };
        _readerThread.Start();
    }

    private void WriteLoop()
    {
        try
        {
            using var writer = new StreamWriter(_pipe!, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = false };
            foreach (var line in _out.GetConsumingEnumerable())
            {
                writer.WriteLine(line);
                writer.Flush();
            }
        }
        catch (Exception)
        {
            // conexión perdida: la detecta el hilo lector
        }
    }

    private void ReadLoop()
    {
        try
        {
            string? line;
            while ((line = _reader!.ReadLine()) != null)
            {
                var msg = IpcMessage.Parse(line);
                if (msg == null) continue;

                if (msg.T == "preview")
                {
                    if (_pending.TryRemove(msg.Id, out var tcs)) tcs.TrySetResult(msg.S);
                    continue;
                }

                _ui!.BeginInvoke(new Action(() => OnMessage(msg)));
            }
        }
        catch (Exception)
        {
            // se trata igual que un cierre de la tubería
        }

        foreach (var tcs in _pending.Values) tcs.TrySetResult(null);
        if (!_closing) _ui!.BeginInvoke(new Action(() => Disconnected?.Invoke()));
    }

    private void OnMessage(IpcMessage msg)
    {
        switch (msg.T)
        {
            case "state":
                Status = msg.S ?? "";
                HasWallpaper = msg.A;
                _manualPause = msg.B;
                StatusChanged?.Invoke(Status);
                break;

            case "error":
                ErrorOccurred?.Invoke(msg.S ?? "");
                break;

            case "library":
                var fresh = SettingsService.FromJson(msg.D);
                if (fresh != null)
                {
                    // Solo lo que el proceso de fondo puede cambiar por su cuenta; el resto lo edita la ventana y no se pisa.
                    Settings.Library = fresh.Library;
                    Settings.Schedule = fresh.Schedule;
                    Settings.RotationPool = fresh.RotationPool;
                    Settings.RotationQueue = fresh.RotationQueue;
                    Settings.RotationNextChange = fresh.RotationNextChange;
                    Settings.CurrentVideo = fresh.CurrentVideo;
                }
                LibraryChanged?.Invoke();
                break;

            case "exit":
                ExitRequested?.Invoke();
                break;
        }
    }

    // ------------------------------------------------------------------ Envío

    private void Send(IpcMessage message)
    {
        try { _out.Add(message.ToLine()); }
        catch (InvalidOperationException) { }   // ya se está cerrando
    }

    /// <summary>Envía los ajustes al proceso de fondo, que los adopta y los guarda en settings.json.</summary>
    public void PushSettings(AppSettings settings) =>
        Send(new IpcMessage { T = "settings", D = SettingsService.ToJson(settings) });

    /// <summary>Pide al proceso de fondo que cierre la aplicación entera.</summary>
    public void RequestExit() => Send(new IpcMessage { T = "exit" });

    // ------------------------------------------------------------------ IManager

    // En el modo de un solo proceso el gestor y la ventana compartían los mismos ajustes, así que cualquier orden del
    // gestor ya veía los cambios de la ventana. Ahora se envían antes de cada orden que guarda o lee ajustes.

    public void Apply(string? videoPath)
    {
        Settings.CurrentVideo = videoPath;   // igual que hace el gestor: así la biblioteca ya lo marca como en uso
        PushSettings(Settings);
        Send(new IpcMessage { T = "apply", S = videoPath });
    }

    public void Rebuild(bool force = false)
    {
        PushSettings(Settings);
        Send(new IpcMessage { T = "rebuild", A = force });
    }

    public void RotateNow()
    {
        PushSettings(Settings);
        Send(new IpcMessage { T = "rotate" });
    }

    public void RefreshStatus() => Send(new IpcMessage { T = "refresh" });

    public void CheckSchedule(bool force = false)
    {
        PushSettings(Settings);
        Send(new IpcMessage { T = "check", A = force });
    }

    public void ForgetVideo(string path)
    {
        PushSettings(Settings);
        Send(new IpcMessage { T = "forget", S = path });
    }

    public void ApplySettings()
    {
        PushSettings(Settings);   // antes de aplicar, el proceso de fondo tiene que tener los ajustes nuevos
        Send(new IpcMessage { T = "applyset" });
    }

    /// <summary>Espera la respuesta del proceso de fondo: se llama fuera del hilo de la interfaz (Task.Run).</summary>
    public string? GetPreviewSource(string video)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        Send(new IpcMessage { T = "preview", Id = id, S = video });

        try
        {
            return tcs.Task.Wait(TimeSpan.FromSeconds(30)) ? tcs.Task.Result : null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Envía lo pendiente (p. ej. los últimos ajustes al cerrar) y cierra la conexión.</summary>
    public void Dispose()
    {
        _closing = true;
        try { _out.CompleteAdding(); } catch { }
        _writerThread?.Join(TimeSpan.FromSeconds(2));
        try { _pipe?.Dispose(); } catch { }
    }
}
