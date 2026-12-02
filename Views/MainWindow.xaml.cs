using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LiveWall.Models;
using LiveWall.Services;
using Microsoft.Win32;

namespace LiveWall.Views;

public class VideoEntry : INotifyPropertyChanged
{
    private bool _isActive;
    private bool _isChecked;
    private ImageSource? _thumb;

    public VideoEntry(string path)
    {
        FullPath = path;
        Fallback = MakeFallback(Name);
        _thumb = ThumbnailService.TryLoad(path);
        if (_thumb == null) _ = LoadThumbAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string FullPath { get; }
    public string Name => Path.GetFileName(FullPath);
    public string Folder => Path.GetDirectoryName(FullPath) ?? "";
    public Brush Fallback { get; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveVisibility)));
        }
    }

    public Visibility ActiveVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }
    private bool _checksVisible;
    /// <summary>Hay una selección múltiple en curso: todas las miniaturas muestran su casilla.</summary>
    public bool ChecksVisible
    {
        get => _checksVisible;
        set
        {
            if (_checksVisible == value) return;
            _checksVisible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChecksVisible)));
        }
    }

    public string InUseLabel => Loc.T("EN USO", "IN USE");
    public string UseAsWallpaperLabel => Loc.T("Usar como fondo", "Use as wallpaper");

    public void NotifyLanguageChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InUseLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UseAsWallpaperLabel)));
    }

    public ImageSource? Thumb
    {
        get => _thumb;
        private set
        {
            _thumb = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
        }
    }

    private async Task LoadThumbAsync()
    {
        var bmp = await ThumbnailService.GenerateAsync(FullPath);
        if (bmp != null) Thumb = bmp;
    }

    /// <summary>Degradado propio de cada vídeo (según su nombre) mientras no hay miniatura.</summary>
    private static Brush MakeFallback(string name)
    {
        uint h = 2166136261;
        foreach (char c in name) h = (h ^ c) * 16777619;
        double hue = h % 360;

        var brush = new LinearGradientBrush(HsvColor(hue, 0.55, 0.46), HsvColor(hue + 45, 0.6, 0.2), 45);
        brush.Freeze();
        return brush;
    }

    private static Color HsvColor(double hue, double s, double v)
    {
        hue = ((hue % 360) + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs(hue / 60 % 2 - 1));
        double m = v - c;
        (double r, double g, double b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}

public partial class MainWindow : Window
{
    private static readonly string[] VideoExtensions = { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".webm" };

    private readonly AppSettings _s;
    private readonly WallpaperManager _m;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly ObservableCollection<VideoEntry> _items = new();
    private FrameworkElement[] _pages = Array.Empty<FrameworkElement>();
    private int _navIndex;
    private int _pageToken;
    private bool _dropVisible;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private Panel? _previewHost;
    private FrameworkElement? _previewLayer;
    private MediaElement? _previewMedia;
    private string? _previewPath;
    private int _previewGen;
    private bool _pointerDown;
    private bool _ready;

    private const double NavStep = 46;   // alto del botón (42) + margen (4)

    public MainWindow(AppSettings settings, WallpaperManager manager)
    {
        InitializeComponent();
        _s = settings;
        _m = manager;

        if (App.AppIcon != null) Icon = App.AppIcon;

        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SettingsService.Save(_s);
        };

        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer.Stop();
            StartPreview();
        };

        _pages = new FrameworkElement[] { PageLibrary, PageSchedule, PagePlayback, PagePerf, PagePause, PageGeneral };
        LibraryList.ItemsSource = _items;

        LoadControls();
        RefreshLibrary();
        UpdateLibraryButtons();

        _m.StatusChanged += OnStatusChanged;
        _m.ErrorOccurred += OnError;
        _m.LibraryChanged += OnLibraryChanged;
        OnStatusChanged(_m.Status);

        _ready = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SettingsService.Save(_s);

        // Con "cerrar a la bandeja" la ventana se cierra de verdad (libera su memoria) y se recrea al abrirla.
        // Sin esa opción, cerrar la ventana cierra la aplicación entera.
        if (!App.IsExiting && !_s.CloseToTray)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(new Action(() => App.Instance.ExitApp()));
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _saveTimer.Stop();
        EndPreview();
        _m.StatusChanged -= OnStatusChanged;
        _m.ErrorOccurred -= OnError;
        _m.LibraryChanged -= OnLibraryChanged;
        CommitPending(refresh: false);   // si se cierra con un borrado pendiente, se confirma
        base.OnClosed(e);

        if (!App.IsExiting)
            Dispatcher.BeginInvoke(new Action(MemoryService.Trim), DispatcherPriority.ApplicationIdle);
    }

    // ------------------------------------------------------------------ Ventana y navegación

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RootGrid.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
        ShowPage(PageLibrary);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton rb) return;

        int index = (rb.Tag as string) switch
        {
            "lib" => 0,
            "sched" => 1,
            "play" => 2,
            "perf" => 3,
            "pause" => 4,
            "general" => 5,
            _ => 0
        };
        if (index == _navIndex) return;
        _navIndex = index;

        // El resaltado se desliza hasta el botón elegido, con un pequeño rebote.
        NavIndicatorMove.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(index * NavStep, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }
            });

        ShowPage(_pages[index]);
    }

    /// <summary>Muestra una página y hace entrar sus bloques uno tras otro (fundido + subida suave).</summary>
    private void ShowPage(FrameworkElement target)
    {
        int token = ++_pageToken;
        EndPreview();

        foreach (var p in _pages)
            if (!ReferenceEquals(p, target)) p.Visibility = Visibility.Collapsed;
        target.Visibility = Visibility.Visible;

        if (target is ScrollViewer sv) sv.ScrollToTop();

        var panel = (target as ScrollViewer)?.Content as Panel ?? target as Panel;
        if (panel == null) return;

        int i = 0;
        foreach (UIElement child in panel.Children)
        {
            if (child.Visibility != Visibility.Visible || ReferenceEquals(child, ErrorBanner)) continue;
            AnimateIn(child, i++, token);
        }
    }

    private void AnimateIn(UIElement el, int index, int token)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var begin = TimeSpan.FromMilliseconds(45 * Math.Min(index, 9));
        var move = new TranslateTransform(0, 16);

        el.RenderTransform = move;
        el.Opacity = 0;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { BeginTime = begin, EasingFunction = ease };
        var rise = new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(460)) { BeginTime = begin, EasingFunction = ease };

        rise.Completed += (_, _) =>
        {
            if (token != _pageToken) return;
            el.BeginAnimation(OpacityProperty, null);
            el.Opacity = 1;
            el.ClearValue(UIElement.RenderTransformProperty);
        };

        el.BeginAnimation(OpacityProperty, fade);
        move.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    // ------------------------------------------------------------------ Biblioteca

    private void AddVideos_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Elige uno o varios vídeos", "Choose one or more videos"),
            Multiselect = true,
            Filter = Loc.T(
                "Vídeos|*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mkv;*.webm|Todos los archivos|*.*",
                "Videos|*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mkv;*.webm|All files|*.*")
        };
        if (dialog.ShowDialog(this) == true)
            AddFiles(dialog.FileNames);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        ShowDropOverlay(false);
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            AddFiles(files);
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        ShowDropOverlay(true);
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        // Al pasar de un control a otro WPF dispara DragLeave; solo se oculta si el cursor sale de la ventana.
        var p = e.GetPosition(this);
        if (p.X > 1 && p.Y > 1 && p.X < ActualWidth - 1 && p.Y < ActualHeight - 1) return;
        ShowDropOverlay(false);
    }

    private void ShowDropOverlay(bool show)
    {
        if (show == _dropVisible) return;
        _dropVisible = show;

        if (show)
        {
            DropOverlay.Visibility = Visibility.Visible;
            DropOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
        }
        else
        {
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
            fade.Completed += (_, _) =>
            {
                if (!_dropVisible) DropOverlay.Visibility = Visibility.Collapsed;
            };
            DropOverlay.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void AddFiles(IEnumerable<string> files)
    {
        bool added = false;
        foreach (var file in files)
        {
            if (!VideoExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
            if (_s.Library.Any(x => string.Equals(x, file, StringComparison.OrdinalIgnoreCase))) continue;
            _s.Library.Add(file);
            added = true;
        }

        if (!added) return;

        SettingsService.Save(_s);
        HideError();

        // Si todavía no hay fondo, el primer vídeo añadido se aplica directamente.
        if (string.IsNullOrEmpty(_s.CurrentVideo))
            _m.Apply(_s.Library.First());

        RefreshLibrary();
    }

    /// <summary>Sincroniza la lista visible con la biblioteca sin recrearla (así solo animan las miniaturas nuevas).</summary>
    private void RefreshLibrary()
    {
        var paths = _s.Library.ToList();

        for (int i = 0; i < paths.Count; i++)
        {
            int found = -1;
            for (int j = i; j < _items.Count; j++)
            {
                if (string.Equals(_items[j].FullPath, paths[i], StringComparison.OrdinalIgnoreCase))
                {
                    found = j;
                    break;
                }
            }

            if (found < 0) _items.Insert(i, new VideoEntry(paths[i]));
            else if (found != i) _items.Move(found, i);
        }

        while (_items.Count > paths.Count)
            _items.RemoveAt(_items.Count - 1);

        foreach (var item in _items)
            item.IsActive = string.Equals(item.FullPath, _s.CurrentVideo, StringComparison.OrdinalIgnoreCase);

        EmptyState.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLibraryButtons();
        RenderSlots();
        RenderPool();
    }

    private void UpdateLibraryButtons()
    {
        int checkedCount = _items.Count(x => x.IsChecked);
        if (checkedCount > 0)
        {
            BtnUse.IsEnabled = checkedCount == 1;
            BtnRemove.IsEnabled = true;
        }
        else
        {
            bool selected = LibraryList.SelectedItem != null;
            BtnUse.IsEnabled = selected;
            BtnRemove.IsEnabled = selected;
        }
        BtnStop.IsEnabled = _m.HasWallpaper;
        BtnClearSelection.Visibility = checkedCount >= 1 ? Visibility.Visible : Visibility.Collapsed;
        TxtBtnClearSel.Text = Loc.T($"Deseleccionar ({checkedCount})", $"Deselect ({checkedCount})");
        foreach (var item in _items) item.ChecksVisible = checkedCount > 0;
    }

    private int _selAnchor = -1;

    private void LibraryList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        bool ctrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
        if (e.Key == System.Windows.Input.Key.A && ctrl)
        {
            foreach (var item in _items) item.IsChecked = true;
            UpdateLibraryButtons();
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Escape && _items.Any(x => x.IsChecked))
        {
            ClearSelection_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Delete && BtnRemove.IsEnabled)
        {
            Remove_Click(sender, e);
            e.Handled = true;
        }
    }

    private void TileCheck_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateLibraryButtons();
    }

    private void LibraryList_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Si la previsualización todavía no ha abierto, el MediaElement aparece entre
        // el mouse-down y el mouse-up y el clic se pierde. Se marca en el mouse-down
        // y no se deja arrancar el vídeo mientras el botón sigue pulsado.
        _pointerDown = true;
        _previewTimer.Stop();
        _previewGen++;

        if (e.OriginalSource is not DependencyObject dep) return;

        bool onButton = false;
        bool onCheck = false;
        ListBoxItem? item = null;
        while (dep != null)
        {
            if (dep is System.Windows.Controls.Button) { onButton = true; break; }
            if (dep is System.Windows.Controls.CheckBox) onCheck = true;
            if (dep is ListBoxItem lbi) { item = lbi; break; }
            dep = VisualTreeHelper.GetParent(dep);
        }

        if (onButton || item?.DataContext is not VideoEntry entry) return;

        var mods = System.Windows.Input.Keyboard.Modifiers;
        bool ctrl = (mods & System.Windows.Input.ModifierKeys.Control) != 0;
        bool shift = (mods & System.Windows.Input.ModifierKeys.Shift) != 0;
        bool multi = _items.Any(x => x.IsChecked);
        if (!onCheck && !multi && !ctrl && !shift) return;

        int idx = _items.IndexOf(entry);
        if (shift && !onCheck)
        {
            // Mayús + clic: marca el rango desde el último clic (o desde la miniatura seleccionada).
            int from = _selAnchor >= 0 && _selAnchor < _items.Count ? _selAnchor : LibraryList.SelectedIndex;
            if (from < 0) from = idx;
            for (int i = Math.Min(from, idx); i <= Math.Max(from, idx); i++) _items[i].IsChecked = true;
        }
        else
        {
            entry.IsChecked = !entry.IsChecked;
            _selAnchor = idx;
        }
        UpdateLibraryButtons();
        e.Handled = true;
    }

    private void LibraryList_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _pointerDown = false;
        if (_previewMedia == null && _previewHost != null && _previewPath != null)
            _previewTimer.Start();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items) item.IsChecked = false;
        LibraryList.UnselectAll();
        UpdateLibraryButtons();
    }

    private void LibraryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLibraryButtons();

    private void LibraryList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (LibraryList.SelectedItem != null) SetWallpaper_Click(sender, e);
    }

    // ------------------------------------------------------------------ Previsualización al pasar el ratón

    private void Tile_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Border card || card.DataContext is not VideoEntry entry) return;
        if (FindPreviewHost(card) is not Panel host) return;

        EndPreview();
        _previewHost = host;
        _previewPath = entry.FullPath;
        if (!_pointerDown)
            _previewTimer.Start();   // pequeña espera para no lanzar vídeos al cruzar la lista con el ratón
    }

    private static Panel? FindPreviewHost(Border card)
    {
        // Grid de la miniatura → primer hijo es el host del vídeo (debajo de la casilla y del ▶).
        if (card.Child is not StackPanel stack || stack.Children.Count == 0 || stack.Children[0] is not Panel grid)
            return null;
        if (grid.Children.Count == 0 || grid.Children[0] is not Panel host)
            return null;
        return host;
    }

    private void Tile_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => EndPreview();

    private async void StartPreview()
    {
        if (_pointerDown || _previewHost == null || _previewPath == null || !File.Exists(_previewPath)) return;

        // Elige la copia ligera (o ninguna si el original es pesado) sin bloquear la interfaz.
        int gen = _previewGen;
        var requested = _previewPath;
        var host = _previewHost;
        string? source = await System.Threading.Tasks.Task.Run(() => _m.GetPreviewSource(requested));
        if (gen != _previewGen || _pointerDown || source == null || !ReferenceEquals(_previewHost, host) || _previewPath != requested)
            return;

        try
        {
            var media = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                IsMuted = true,
                Stretch = Stretch.UniformToFill,
                IsHitTestVisible = false
            };

            // Capa recortada con las esquinas superiores redondeadas de la miniatura (224 x 127).
            var layer = new Border
            {
                Opacity = 0,
                IsHitTestVisible = false,
                Clip = Geometry.Parse("M0,12 A12,12 0 0 1 12,0 H212 A12,12 0 0 1 224,12 V127 H0 Z"),
                Child = media
            };

            media.MediaOpened += (_, _) =>
            {
                if (!ReferenceEquals(media, _previewMedia)) return;
                layer.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)));
            };
            media.MediaEnded += (_, _) =>
            {
                if (!ReferenceEquals(media, _previewMedia)) return;
                media.Position = TimeSpan.Zero;
                media.Play();
            };
            media.MediaFailed += (_, _) =>
            {
                // Formato que el reproductor de Windows no abre: se queda la miniatura fija.
                if (ReferenceEquals(media, _previewMedia)) EndPreview();
            };

            _previewMedia = media;
            _previewLayer = layer;

            // Encima de la miniatura, pero dentro del host: la casilla y el ▶ quedan fuera y se pueden pulsar
            // aunque el vídeo todavía no haya abierto.
            host.Children.Add(layer);

            media.Source = new Uri(source);
            media.Play();
        }
        catch (Exception ex)
        {
            Logger.Write("Previsualización: " + ex.Message);
            EndPreview();
        }
    }

    private void EndPreview()
    {
        _previewGen++;
        _previewTimer.Stop();

        var media = _previewMedia;
        var layer = _previewLayer;
        var host = _previewHost;
        _previewMedia = null;
        _previewLayer = null;
        _previewHost = null;
        _previewPath = null;

        if (media != null)
        {
            try { media.Stop(); media.Close(); media.Source = null; } catch { }
        }
        if (layer != null && host != null)
            host.Children.Remove(layer);
    }

    private void TilePlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not VideoEntry entry) return;
        HideError();
        _m.Apply(entry.FullPath);
        RefreshLibrary();
    }

    private void SetWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var checkedItems = _items.Where(x => x.IsChecked).ToList();
        VideoEntry? entry = checkedItems.Count == 1
            ? checkedItems[0]
            : (checkedItems.Count == 0 ? LibraryList.SelectedItem as VideoEntry : null);
        if (entry == null) return;
        HideError();
        _m.Apply(entry.FullPath);
        RefreshLibrary();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var checkedItems = _items.Where(x => x.IsChecked).ToList();
        var toRemove = checkedItems.Count > 0
            ? checkedItems
            : (LibraryList.SelectedItem is VideoEntry single ? new List<VideoEntry> { single } : new List<VideoEntry>());
        if (toRemove.Count == 0) return;

        if (toRemove.Count >= 2)
        {
            var ask = System.Windows.MessageBox.Show(this,
                Loc.T($"¿Quitar {toRemove.Count} vídeos de la biblioteca?\n\nSe borrarán también sus copias optimizadas y miniaturas.",
                      $"Remove {toRemove.Count} videos from the library?\n\nTheir optimized copies and thumbnails will be deleted too."),
                "LiveWall", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes) return;
        }

        // Si había un aviso anterior pendiente, se confirma ya (el nuevo se puede deshacer por separado).
        CommitPending();

        var items = new List<(string Path, int Index)>();
        foreach (var entry in toRemove)
        {
            int idx = _s.Library.FindIndex(x => string.Equals(x, entry.FullPath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) items.Add((entry.FullPath, idx));
        }
        if (items.Count == 0) return;

        string? removedCurrentPath = null;
        foreach (var (path, _) in items)
        {
            _s.Library.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(_s.CurrentVideo, path, StringComparison.OrdinalIgnoreCase))
                removedCurrentPath = path;
        }

        if (removedCurrentPath != null)
            _m.Apply(null);
        else
            SettingsService.Save(_s);

        RefreshLibrary();

        // El borrado de miniaturas, copias y referencias se hace al terminar los 3 s, salvo que se pulse «Deshacer».
        _pending = new PendingRemoval(items, removedCurrentPath);
        ShowUndoToast(items.Count);
    }

    // ---- Quitar con «Deshacer»

    private sealed record PendingRemoval(List<(string Path, int Index)> Items, string? CurrentPath);

    private PendingRemoval? _pending;
    private DispatcherTimer? _undoTimer;
    private static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(3);

    private void ShowUndoToast(int count)
    {
        TxtUndo.Text = count == 1
            ? Loc.T("Vídeo quitado", "Video removed")
            : Loc.T($"{count} vídeos quitados", $"{count} videos removed");
        BtnUndo.Content = Loc.T("Deshacer", "Undo");

        UndoToast.Visibility = Visibility.Visible;
        UndoToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        UndoShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(22, 0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        // La barra se vacía en los 3 s que quedan para deshacer.
        UndoScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0, UndoTime));

        if (_undoTimer == null)
        {
            _undoTimer = new DispatcherTimer { Interval = UndoTime };
            _undoTimer.Tick += (_, _) =>
            {
                _undoTimer.Stop();
                CommitPending();
                HideUndoToast();
            };
        }
        _undoTimer.Stop();
        _undoTimer.Start();
    }

    private void HideUndoToast()
    {
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) =>
        {
            if (_pending == null) UndoToast.Visibility = Visibility.Collapsed;
        };
        UndoToast.BeginAnimation(OpacityProperty, fade);
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        var p = _pending;
        if (p == null) return;
        _pending = null;
        _undoTimer?.Stop();
        HideUndoToast();

        // Se reinsertan en su posición original (en orden ascendente, así quedan donde estaban).
        foreach (var (path, index) in p.Items.OrderBy(i => i.Index))
        {
            if (!_s.Library.Contains(path, StringComparer.OrdinalIgnoreCase))
                _s.Library.Insert(Math.Min(index, _s.Library.Count), path);
        }

        if (p.CurrentPath != null)
            _m.Apply(p.CurrentPath);   // volvía a ser el fondo en uso
        else
            SettingsService.Save(_s);

        RefreshLibrary();
    }

    /// <summary>Confirma el borrado pendiente: ahora sí se eliminan miniaturas, copias y referencias del vídeo.</summary>
    private void CommitPending(bool refresh = true)
    {
        var p = _pending;
        if (p == null) return;
        _pending = null;
        _undoTimer?.Stop();

        foreach (var (path, _) in p.Items)
        {
            // Si se volvió a añadir mientras tanto, no se borra nada.
            if (!_s.Library.Contains(path, StringComparer.OrdinalIgnoreCase))
                _m.ForgetVideo(path);
        }

        if (refresh)
        {
            RenderSlots();
            RenderPool();
            UpdateScheduleNote();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _m.Apply(null);
        RefreshLibrary();
    }

    // ------------------------------------------------------------------ Estado

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _m.ManualPause = !_m.ManualPause;
        OnStatusChanged(_m.Status);
    }

    private void OnStatusChanged(string status)
    {
        TxtStatus.Text = status;
        TxtPause.Text = _m.ManualPause ? Loc.T("Reanudar", "Resume") : Loc.T("Pausar", "Pause");
        PauseIcon.Data = (Geometry)FindResource(_m.ManualPause ? "IcoPlay" : "IcoPause");
        BtnPause.IsEnabled = _m.HasWallpaper;
        BtnStop.IsEnabled = _m.HasWallpaper;

        // Punto de estado: verde (con onda) reproduciendo, ámbar en pausa, rojo con error, gris sin fondo.
        Color color;
        bool live = false;
        if (!_m.HasWallpaper) color = Color.FromRgb(0x5B, 0x60, 0x75);
        else if (status.StartsWith("Error", StringComparison.OrdinalIgnoreCase)) color = Color.FromRgb(0xFF, 0x6B, 0x6B);
        else if (_m.ManualPause || status.StartsWith("Pausado", StringComparison.OrdinalIgnoreCase)) color = Color.FromRgb(0xF5, 0xB5, 0x44);
        else { color = Color.FromRgb(0x4A, 0xDE, 0x80); live = true; }

        DotBrush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(color, TimeSpan.FromMilliseconds(300)));
        DotRing.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnError(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnError(message)));
            return;
        }

        TxtError.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
        ErrorBanner.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
        ErrorMove.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(360))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void OnLibraryChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshLibrary));
            return;
        }
        RefreshLibrary();
    }

    private void HideError() => ErrorBanner.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------------ Ajustes

    private static string GetSeg(Panel panel) =>
        panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? "";

    private static void SetSeg(Panel panel, string tag)
    {
        foreach (var r in panel.Children.OfType<RadioButton>())
            r.IsChecked = (r.Tag as string) == tag;
    }

    private static T ParseEnum<T>(string value, T fallback) where T : struct, Enum =>
        Enum.TryParse(value, out T result) ? result : fallback;

    private static int ParseInt(string value, int fallback) =>
        int.TryParse(value, out int result) ? result : fallback;

    private void LoadControls()
    {
        ChkMuted.IsChecked = _s.Muted;
        SldVolume.Value = _s.Volume;
        SldSpeed.Value = _s.Speed;
        SetSeg(SegFit, _s.Fit.ToString());
        SetSeg(SegMonitors, _s.Monitors.ToString());

        SetSeg(SegFps, _s.FpsLimit.ToString());
        ChkShrink.IsChecked = _s.ShrinkToScreen;
        SetSeg(SegPriority, _s.Priority.ToString());
        SetSeg(SegInterval, _s.CheckIntervalMs.ToString());

        ChkPauseMax.IsChecked = _s.PauseOnMaximized;
        ChkPauseFull.IsChecked = _s.PauseOnFullscreen;
        ChkPauseBattery.IsChecked = _s.PauseOnBattery;
        ChkPauseBatterySaver.IsChecked = _s.PauseOnBatterySaver;
        ChkPauseLock.IsChecked = _s.PauseOnLock;
        TxtIgnored.Text = string.Join(", ", _s.IgnoredProcesses);

        ChkSchedule.IsChecked = _s.ScheduleEnabled;
        SetSeg(SegSchedMode, _s.ScheduleMode.ToString());
        SetSeg(SegRotPool, _s.RotationUsePool ? "Pick" : "All");
        UpdateRotationHoursUi();
        UpdateScheduleMode();

        ChkStartup.IsChecked = _s.StartWithWindows;
        ChkStartMin.IsChecked = _s.StartMinimized;
        ChkCloseTray.IsChecked = _s.CloseToTray;
        SetSeg(SegLanguage, string.Equals(_s.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "es");
        ApplyLocalization();

        UpdateLabels();
        RenderMonitorCanvas();
    }

    private void ReadControls()
    {
        _s.Muted = ChkMuted.IsChecked == true;
        _s.Volume = Math.Round(SldVolume.Value, 2);
        _s.Speed = Math.Round(SldSpeed.Value, 2);
        _s.Fit = ParseEnum(GetSeg(SegFit), _s.Fit);
        _s.Monitors = ParseEnum(GetSeg(SegMonitors), _s.Monitors);

        _s.FpsLimit = ParseInt(GetSeg(SegFps), _s.FpsLimit);
        _s.ShrinkToScreen = ChkShrink.IsChecked == true;
        _s.Priority = ParseEnum(GetSeg(SegPriority), _s.Priority);
        _s.CheckIntervalMs = ParseInt(GetSeg(SegInterval), _s.CheckIntervalMs);

        _s.PauseOnMaximized = ChkPauseMax.IsChecked == true;
        _s.PauseOnFullscreen = ChkPauseFull.IsChecked == true;
        _s.PauseOnBattery = ChkPauseBattery.IsChecked == true;
        _s.PauseOnBatterySaver = ChkPauseBatterySaver.IsChecked == true;
        _s.PauseOnLock = ChkPauseLock.IsChecked == true;
        _s.IgnoredProcesses = TxtIgnored.Text
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        _s.StartWithWindows = ChkStartup.IsChecked == true;
        _s.StartMinimized = ChkStartMin.IsChecked == true;
        _s.CloseToTray = ChkCloseTray.IsChecked == true;
    }

    private void RenderThemes()
    {
        ThemePanel.Children.Clear();
        foreach (var t in ThemeService.All)
        {
            bool selected = t.Id == ThemeService.Current.Id;
            var dot = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(9),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = ThemeService.Linear(ThemeService.C(t.Grad1), ThemeService.C(t.Grad2), new Point(1, 1))
            };
            var name = new TextBlock
            {
                Text = Loc.T(t.NameEs, t.NameEn),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 9, 0, 0),
                Foreground = new SolidColorBrush(ThemeService.C(t.Fg))
            };
            var tile = new Border
            {
                Width = 112,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(11),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(2),
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = new SolidColorBrush(ThemeService.C(t.Bg)),
                BorderBrush = new SolidColorBrush(ThemeService.C(selected ? t.Accent : t.Line)),
                Child = new StackPanel { Children = { dot, name } }
            };
            string id = t.Id;
            tile.MouseLeftButtonUp += (_, _) => SetTheme(id);
            ThemePanel.Children.Add(tile);
        }
    }

    private void SetTheme(string id)
    {
        if (!_ready || id == ThemeService.Current.Id) return;
        _s.Theme = id;
        SettingsService.Save(_s);
        ThemeService.Apply(id);   // la interfaz y la bandeja se repintan al instante
        RenderThemes();
    }

    private void OnLanguageChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        string lang = GetSeg(SegLanguage);
        if (string.IsNullOrEmpty(lang)) return;
        _s.Language = lang;
        Loc.SetLanguage(lang);
        SettingsService.Save(_s);
        ApplyLocalization();
    }

    private void ApplyLocalization()
    {
        // Sidebar & Window
        TxtAppSub.Text = Loc.T("Fondos animados", "Live wallpapers");
        TxtNavLib.Text = Loc.T("Biblioteca", "Library");
        TxtNavSched.Text = Loc.T("Programación", "Schedule");
        TxtNavPlay.Text = Loc.T("Reproducción", "Playback");
        TxtNavPerf.Text = Loc.T("Rendimiento", "Performance");
        TxtNavPause.Text = Loc.T("Pausa automática", "Auto-pause");
        TxtNavGeneral.Text = Loc.T("General", "General");
        TxtStatusHeader.Text = Loc.T("ESTADO", "STATUS");
        BtnWinMin.ToolTip = Loc.T("Minimizar", "Minimize");
        BtnWinClose.ToolTip = Loc.T("Cerrar", "Close");
        TxtDropHint.Text = Loc.T("Suelta para añadir a tu biblioteca", "Drop to add to your library");

        // Biblioteca / Library
        TxtLibTitle.Text = Loc.T("Biblioteca", "Library");
        TxtLibSub.Text = Loc.T(
            "Tus vídeos. Doble clic o el botón ▶ de cada miniatura para usarlo como fondo.",
            "Your videos. Double-click or press ▶ on any thumbnail to set it as wallpaper.");
        TxtAddVideo.Text = Loc.T("Añadir vídeo", "Add video");
        TxtEmptyTitle.Text = Loc.T("Arrastra aquí tus vídeos", "Drag your videos here");
        TxtEmptySub.Text = Loc.T(
            "MP4, MKV, WebM, MOV, AVI… Recomendado: MP4 (H.264).",
            "MP4, MKV, WebM, MOV, AVI… Recommended: MP4 (H.264).");
        BtnEmptyChoose.Content = Loc.T("Elegir vídeos…", "Choose videos…");
        TxtBtnUse.Text = Loc.T("Usar como fondo", "Use as wallpaper");
        TxtBtnRemove.Text = Loc.T("Quitar de la lista", "Remove from list");
        TxtBtnStop.Text = Loc.T("Detener fondo", "Stop wallpaper");
        TxtBtnClearSel.Text = Loc.T("Deseleccionar todo", "Deselect all");
        foreach (var item in _items) item.NotifyLanguageChanged();

        // Programación / Schedule
        TxtSchedTitle.Text = Loc.T("Programación", "Schedule");
        TxtSchedSub.Text = Loc.T(
            "Cambia el fondo solo: según la hora (día y noche) o rotando entre tus vídeos.",
            "Change wallpaper automatically: by time of day (day & night) or rotating through your videos.");
        TxtSchedAutoTitle.Text = Loc.T("Cambiar el fondo automáticamente", "Change wallpaper automatically");
        TxtSchedAutoHint.Text = Loc.T(
            "Cada franja dura hasta que empieza la siguiente, y la última llega hasta la primera del día siguiente.",
            "Each slot lasts until the next one starts, and the last one wraps around to the next day.");
        TxtSchedModeTitle.Text = Loc.T("Modo", "Mode");
        TxtSchedModeHint.Text = Loc.T(
            "Franjas: a horas exactas. Rotación: cada cierto tiempo, en orden aleatorio.",
            "Slots: at exact times. Rotation: every set interval, in random order.");
        RbSchedSlots.Content = Loc.T("Franjas horarias", "Time slots");
        RbSchedRot.Content = Loc.T("Rotación aleatoria", "Random rotation");
        TxtRotEveryTitle.Text = Loc.T("Cambiar cada", "Change every");
        TxtRotEveryHint.Text = Loc.T(
            "No se repite ninguno hasta que han salido todos los vídeos del grupo.",
            "None repeats until every video in the group has played.");
        TxtRotUnit.Text = Loc.T("horas", "hours");
        TxtPoolTitle.Text = Loc.T("Vídeos de la rotación", "Rotation videos");
        TxtPoolHint.Text = Loc.T("Toda la biblioteca, o solo los que marques.", "The whole library, or only the ones you tick.");
        RbPoolAll.Content = Loc.T("Toda la biblioteca", "Whole library");
        RbPoolPick.Content = Loc.T("Elegir vídeos", "Pick videos");
        BtnPoolAll.Content = Loc.T("Marcar todos", "Tick all");
        BtnPoolNone.Content = Loc.T("Quitar todos", "Clear all");
        BtnRotateNow.Content = Loc.T("Cambiar ahora", "Change now");
        TxtSlotsTitle.Text = Loc.T("Franjas horarias", "Time slots");
        TxtSlotsHint.Text = Loc.T(
            "Elige la hora de inicio (24 h) con − y + (horas y minutos de 5 en 5) y el vídeo de la franja.",
            "Set the start time (24 h) with − and + (hours and 5-minute steps) and pick the video for each slot.");
        BtnSlotsPreset.Content = Loc.T("Día y noche", "Day & night");
        BtnAddSlot.Content = Loc.T("+ Añadir franja", "+ Add slot");
        EmptySlots.Text = Loc.T(
            "Todavía no hay franjas. Pulsa «Día y noche» para empezar con dos (07:00 y 20:00) o añade las tuyas.",
            "No slots yet. Click \"Day & night\" to start with two (07:00 and 20:00) or add your own.");

        // Reproducción / Playback
        TxtPlayTitle.Text = Loc.T("Reproducción", "Playback");
        TxtPlaySub.Text = Loc.T("Cómo se muestra el vídeo en tu escritorio.", "How the video is displayed on your desktop.");
        TxtMuteTitle.Text = Loc.T("Silenciar", "Mute");
        TxtMuteHint.Text = Loc.T("Los fondos suelen ir sin sonido.", "Wallpapers are usually muted.");
        TxtVolTitle.Text = Loc.T("Volumen", "Volume");
        TxtSpeedTitle.Text = Loc.T("Velocidad", "Speed");
        TxtSpeedHint.Text = Loc.T("Reducirla también baja un poco el consumo.", "Lowering it also reduces resource usage slightly.");
        TxtFitTitle.Text = Loc.T("Ajuste de imagen", "Scaling mode");
        TxtFitHint.Text = Loc.T("Rellenar recorta los bordes; Ajustar deja franjas negras.", "Fill crops the edges; Fit leaves black bars.");
        RbFitFill.Content = Loc.T("Rellenar", "Fill");
        RbFitFit.Content = Loc.T("Ajustar", "Fit");
        RbFitStretch.Content = Loc.T("Estirar", "Stretch");
        RbFitCenter.Content = Loc.T("Centrar", "Center");
        TxtMonTitle.Text = Loc.T("Monitores", "Monitors");
        TxtMonHint.Text = Loc.T(
            "«Extender» continúa el vídeo por todos los monitores; un solo monitor consume menos.",
            "\"Span\" stretches the video across all monitors; a single monitor uses fewer resources.");
        RbMonAll.Content = Loc.T("Todos", "All");
        RbMonSpan.Content = Loc.T("Extender", "Span");
        RbMonPrimary.Content = Loc.T("Solo el principal", "Primary only");
        TxtMonLayoutTitle.Text = Loc.T("Organizar monitores", "Arrange monitors");
        TxtMonLayoutHint.Text = Loc.T(
            "Arrastra cada pantalla para decidir qué parte del vídeo se muestra en ella.",
            "Drag each screen to choose which part of the video it displays.");
        BtnMonReset.Content = Loc.T("Restablecer", "Reset");

        // Rendimiento / Performance
        TxtPerfTitle.Text = Loc.T("Rendimiento", "Performance");
        TxtPerfSub.Text = Loc.T("Controla cuántos recursos usa el fondo animado.", "Control how many resources the live wallpaper uses.");
        TxtFpsTitle.Text = Loc.T("Límite de FPS del vídeo", "Video FPS limit");
        TxtFpsHint.Text = Loc.T(
            "Reduce los fotogramas por segundo del vídeo para gastar menos CPU y GPU. Solo baja: si el vídeo ya va a menos FPS que el límite, no se toca. Al cambiarlo, el vídeo se reinicia.",
            "Reduces video frame rate to use less CPU and GPU. Only caps downwards: videos already below the limit are untouched. Changing this restarts the video.");
        RbFpsUnlimited.Content = Loc.T("Sin límite", "Unlimited");
        TxtShrinkTitle.Text = Loc.T("Reducir el vídeo a la resolución de la pantalla", "Downscale video to screen resolution");
        TxtShrinkHint.Text = Loc.T(
            "Si el vídeo es mayor que tu pantalla (p. ej. 4K en un portátil), prepara una copia a su tamaño: menos carga de GPU y de memoria. Si cambias de monitor o de resolución, se prepara otra copia para el nuevo tamaño. No se aplica con el ajuste «Centrar».",
            "If the video is larger than your screen (e.g. 4K on a laptop), prepares a copy at your screen size for lower GPU and memory load. Re-created if your monitor or resolution changes. Not applied with \"Center\".");
        TxtPrioTitle.Text = Loc.T("Prioridad del proceso", "Process priority");
        TxtPrioHint.Text = Loc.T("Baja evita que el fondo compita con tus juegos y programas.", "Low prevents the wallpaper from competing with your games and apps.");
        RbPrioNormal.Content = Loc.T("Normal", "Normal");
        RbPrioLow.Content = Loc.T("Baja", "Low");
        RbPrioIdle.Content = Loc.T("Mínima", "Idle");
        TxtIntervalTitle.Text = Loc.T("Frecuencia de comprobación", "Check interval");
        TxtIntervalHint.Text = Loc.T("Cada cuánto se revisa si hay ventanas tapando el fondo.", "How often LiveWall checks if windows are covering the wallpaper.");
        RbInt500.Content = Loc.T("0,5 s", "0.5 s");

        // Pausa automática / Auto-pause
        TxtPauseTitle.Text = Loc.T("Pausa automática", "Auto-pause");
        TxtPauseSub.Text = Loc.T(
            "Cuando el fondo no se ve, se pausa para no gastar CPU, GPU ni batería. Se reanuda solo.",
            "When the wallpaper isn't visible, it pauses to save CPU, GPU, and battery. Resumes automatically.");
        TxtPauseMaxTitle.Text = Loc.T("Pausar con una ventana maximizada", "Pause on maximized window");
        TxtPauseMaxHint.Text = Loc.T("Se comprueba monitor a monitor: solo se pausa el que está tapado.", "Checked per monitor: only the covered monitor pauses.");
        TxtPauseFullTitle.Text = Loc.T("Pausar con aplicaciones a pantalla completa", "Pause on fullscreen apps");
        TxtPauseFullHint.Text = Loc.T("Juegos, vídeos en pantalla completa, presentaciones…", "Games, fullscreen videos, presentations…");
        TxtPauseBatTitle.Text = Loc.T("Pausar con batería", "Pause on battery");
        TxtPauseBatHint.Text = Loc.T("En portátiles desenchufados. No afecta a equipos de sobremesa.", "On unplugged laptops. Does not affect desktop PCs.");
        TxtPauseSaverTitle.Text = Loc.T("Pausar con el ahorro de batería", "Pause on battery saver");
        TxtPauseSaverHint.Text = Loc.T(
            "Cuando Windows está en ahorro de batería o en modo «Mejor eficiencia energética». No es lo mismo que estar desenchufado.",
            "When Windows Battery Saver or \"Best power efficiency\" mode is active. Not the same as simply being unplugged.");
        TxtPauseLockTitle.Text = Loc.T("Pausar con la sesión bloqueada", "Pause when session is locked");
        TxtIgnoredTitle.Text = Loc.T("Programas que no deben pausar el fondo", "Apps that should not pause the wallpaper");
        TxtIgnoredHint.Text = Loc.T(
            "Nombres de proceso separados por comas (sin .exe), p. ej. Rainmeter, Widgets.",
            "Comma-separated process names (without .exe), e.g. Rainmeter, Widgets.");

        // General
        TxtGeneralTitle.Text = Loc.T("General", "General");
        TxtGeneralSub.Text = Loc.T(
            "LiveWall sigue funcionando en segundo plano desde el icono de la bandeja del sistema.",
            "LiveWall keeps running in the background from the system tray icon.");
        TxtThemeTitle.Text = Loc.T("Tema de color", "Color theme");
        TxtThemeHint.Text = Loc.T("Cambia los colores de la aplicación y del icono de la bandeja.", "Changes the app colors and the tray icon.");
        RenderThemes();
        TxtLangTitle.Text = Loc.T("Idioma", "Language");
        TxtLangHint.Text = Loc.T("Elige el idioma de la interfaz.", "Choose the interface language.");
        TxtStartupTitle.Text = Loc.T("Iniciar con Windows", "Start with Windows");
        TxtStartMinTitle.Text = Loc.T("Arrancar minimizado", "Start minimized");
        TxtStartMinHint.Text = Loc.T("Al iniciar con Windows, solo aparece el icono de la bandeja.", "When starting with Windows, only the tray icon appears.");
        TxtCloseTrayTitle.Text = Loc.T("Cerrar la ventana la envía a la bandeja", "Closing the window sends it to tray");
        TxtCloseTrayHint.Text = Loc.T("Si lo desactivas, cerrar la ventana cierra LiveWall.", "If disabled, closing the window exits LiveWall.");
        TxtOpenData.Text = Loc.T("Abrir carpeta de datos y log", "Open data & log folder");
        TxtExitApp.Text = Loc.T("Salir de LiveWall", "Exit LiveWall");

        RenderSlots();
        RenderPool();
        _m.RefreshStatus();
        OnStatusChanged(_m.Status);
    }

    private void UpdateLabels()
    {
        TxtVolume.Text = $"{(int)Math.Round(SldVolume.Value * 100)} %";
        TxtSpeed.Text = SldSpeed.Value.ToString("0.00", CultureInfo.CurrentCulture) + "×";
        SldVolume.IsEnabled = ChkMuted.IsChecked != true;
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        bool startupBefore = _s.StartWithWindows;

        ReadControls();
        UpdateLabels();

        if (_s.StartWithWindows != startupBefore)
            StartupService.Set(_s.StartWithWindows);

        _saveTimer.Stop();
        _saveTimer.Start();
        _m.ApplySettings();
        RenderMonitorCanvas();
    }

    private void OnSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => OnChanged(sender, e);

    // ------------------------------------------------------------------ Programación por horas

    private void OnScheduleToggle(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _s.ScheduleEnabled = ChkSchedule.IsChecked == true;
        SaveSchedule();
    }

    private void OnScheduleMode(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _s.ScheduleMode = ParseEnum(GetSeg(SegSchedMode), _s.ScheduleMode);
        UpdateScheduleMode();
        SaveSchedule();
    }

    private void UpdateScheduleMode()
    {
        bool rot = _s.ScheduleMode == ScheduleMode.Rotation;
        CardRotation.Visibility = rot ? Visibility.Visible : Visibility.Collapsed;
        CardSlots.Visibility = rot ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetRotationHours(double h)
    {
        h = Math.Clamp(h, 0.5, 72);
        _s.RotationHours = h;
        // El próximo cambio se recalcula con el nuevo intervalo.
        if (_s.RotationNextChange > DateTime.Now) _s.RotationNextChange = DateTime.Now.AddHours(h);
        Logger.Write($"Rotación: intervalo cambiado a {h} h.");
        _saveTimer.Stop();
        _saveTimer.Start();
        UpdateRotationHoursUi();
        UpdateScheduleNote();
    }

    private void UpdateRotationHoursUi()
    {
        double h = _s.RotationHours;
        TxtRotHours.Text = h.ToString("0.##", CultureInfo.CurrentCulture);
        SetSeg(SegRotHours, Math.Abs(h - Math.Round(h)) < 1e-9 ? ((int)Math.Round(h)).ToString() : "");
    }

    /// <summary>− / +: de 30 min a 1 h, y de hora en hora hasta 72 h.</summary>
    private void RotStep_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        double h = _s.RotationHours;
        bool up = (sender as FrameworkElement)?.Tag as string == "1";
        h = up ? (h < 1 ? 1 : Math.Floor(h) + 1) : (h <= 1 ? 0.5 : Math.Ceiling(h) - 1);
        SetRotationHours(h);
    }

    private void RotPreset_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (double.TryParse((sender as FrameworkElement)?.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
            SetRotationHours(h);
    }

    // ---- Grupo de vídeos de la rotación

    private void RotPool_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _s.RotationUsePool = GetSeg(SegRotPool) == "Pick";
        // Al elegir por primera vez se parte de todos marcados para ir quitando.
        if (_s.RotationUsePool && !_s.RotationPool.Any(p => _s.Library.Contains(p, StringComparer.OrdinalIgnoreCase)))
            _s.RotationPool = _s.Library.ToList();
        PoolChanged();
    }

    private void PoolAll_Click(object sender, RoutedEventArgs e)
    {
        _s.RotationPool = _s.Library.ToList();
        PoolChanged();
    }

    private void PoolNone_Click(object sender, RoutedEventArgs e)
    {
        _s.RotationPool = new List<string>();
        PoolChanged();
    }

    private void PoolChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox chk || chk.Tag is not string path) return;
        _s.RotationPool.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (chk.IsChecked == true) _s.RotationPool.Add(path);
        PoolChanged(renderChips: false);
    }

    /// <summary>El grupo cambió: la «bolsa» del ciclo se rehace con el nuevo grupo en el próximo cambio.</summary>
    private void PoolChanged(bool renderChips = true)
    {
        _s.RotationQueue.Clear();
        SettingsService.Save(_s);
        if (renderChips) RenderPool();
        else UpdatePoolUi();
        UpdateScheduleNote();
    }

    private void RenderPool()
    {
        PoolPanel.Children.Clear();
        foreach (var path in _s.Library)
        {
            var chk = new CheckBox
            {
                Style = (Style)FindResource("PoolChip"),
                Tag = path,
                ToolTip = path,
                IsChecked = _s.RotationPool.Contains(path, StringComparer.OrdinalIgnoreCase),
                Content = new TextBlock
                {
                    Text = Path.GetFileNameWithoutExtension(path),
                    MaxWidth = 230,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            chk.Click += PoolChip_Click;
            PoolPanel.Children.Add(chk);
        }
        UpdatePoolUi();
    }

    private void UpdatePoolUi()
    {
        PoolBox.Visibility = _s.RotationUsePool && _s.Library.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RotateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_s.Library.Count == 0)
        {
            UpdateScheduleNote();
            return;
        }
        _m.RotateNow();
        UpdateScheduleNote();
    }

    /// <summary>Ordena las franjas por hora, guarda, redibuja y aplica enseguida la que toca ahora.</summary>
    private void SaveSchedule()
    {
        _s.Schedule = _s.Schedule
            .OrderBy(x => ScheduleHelper.TryParseTime(x.Start, out var t) ? t : TimeSpan.MaxValue)
            .ToList();
        SettingsService.Save(_s);
        RenderSlots();
        _m.CheckSchedule(force: true);
    }

    private void AddSlot_Click(object sender, RoutedEventArgs e)
    {
        if (_s.Library.Count == 0)
        {
            UpdateScheduleNote();
            return;
        }

        var used = _s.Schedule.Select(x => x.Start).ToHashSet();
        var valid = ScheduleHelper.Valid(_s.Schedule);
        var t = valid.Count == 0 ? new TimeSpan(8, 0, 0) : valid[^1].Start + TimeSpan.FromHours(2);
        t = new TimeSpan(t.Hours, t.Minutes, 0);   // da la vuelta a medianoche
        for (int i = 0; i < 96 && used.Contains(ScheduleHelper.Format(t)); i++)
        {
            t += TimeSpan.FromMinutes(15);
            t = new TimeSpan(t.Hours, t.Minutes, 0);
        }

        _s.Schedule.Add(new ScheduleSlot
        {
            Start = ScheduleHelper.Format(t),
            Video = _s.Library[_s.Schedule.Count % _s.Library.Count]
        });
        SaveSchedule();
    }

    private void SlotsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_s.Library.Count == 0)
        {
            UpdateScheduleNote();
            return;
        }

        _s.Schedule = new List<ScheduleSlot>
        {
            new() { Start = "07:00", Video = _s.Library[0] },
            new() { Start = "20:00", Video = _s.Library[Math.Min(1, _s.Library.Count - 1)] }
        };
        SaveSchedule();
    }

    private void UpdateScheduleNote()
    {
        if (_s.Library.Count == 0)
        {
            TxtSchedNote.Text = TxtRotNote.Text = Loc.T(
                "Añade primero vídeos a la biblioteca para poder programarlos.",
                "Add videos to your library first to schedule them.");
            return;
        }

        int poolCount = _s.RotationUsePool
            ? _s.Library.Count(v => _s.RotationPool.Contains(v, StringComparer.OrdinalIgnoreCase))
            : _s.Library.Count;
        TxtRotNote.Text = poolCount == 0
            ? Loc.T("Marca al menos un vídeo para poder rotar.", "Tick at least one video to rotate.")
            : !_s.ScheduleEnabled ? Loc.T("La programación está desactivada.", "Schedule is disabled.")
            : _s.RotationNextChange > DateTime.Now
                ? Loc.T(
                    $"Próximo cambio a las {_s.RotationNextChange:HH:mm}" + (_s.RotationNextChange.Date != DateTime.Today ? $" ({_s.RotationNextChange:dd/MM})" : "")
                        + $". Faltan {_s.RotationQueue.Count} vídeo(s) para completar el ciclo.",
                    $"Next change at {_s.RotationNextChange:HH:mm}" + (_s.RotationNextChange.Date != DateTime.Today ? $" ({_s.RotationNextChange:dd/MM})" : "")
                        + $". {_s.RotationQueue.Count} video(s) left in this cycle.")
                : "";

        var active = _s.ScheduleEnabled ? ScheduleHelper.GetActive(_s.Schedule, DateTime.Now.TimeOfDay) : null;
        TxtSchedNote.Text = active == null
            ? (_s.ScheduleEnabled ? "" : Loc.T("La programación está desactivada.", "Schedule is disabled."))
            : Loc.T(
                $"Ahora toca: {Path.GetFileNameWithoutExtension(active.Value.Slot.Video)} (desde las {ScheduleHelper.Format(active.Value.Start)}).",
                $"Now playing: {Path.GetFileNameWithoutExtension(active.Value.Slot.Video)} (since {ScheduleHelper.Format(active.Value.Start)}).");
    }

    private void RenderSlots()
    {
        SlotsPanel.Children.Clear();
        EmptySlots.Visibility = _s.Schedule.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _s.Schedule.Count; i++)
        {
            var slot = _s.Schedule[i];
            string range;
            if (_s.Schedule.Count == 1) range = Loc.T("todo el día", "all day");
            else
            {
                var next = _s.Schedule[(i + 1) % _s.Schedule.Count];
                range = Loc.T("hasta las ", "until ") + next.Start;
            }
            SlotsPanel.Children.Add(BuildSlotRow(slot, range));
        }

        UpdateScheduleNote();
    }

    private UIElement BuildSlotRow(ScheduleSlot slot, string range)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Hora de inicio: se elige con − / + (horas de 1 en 1, minutos de 5 en 5), sin escribir
        ScheduleHelper.TryParseTime(slot.Start, out var cur);
        int curH = cur.Hours, curM = cur.Minutes;

        void Move(bool hours, bool up)
        {
            int h = curH, m = curM;
            for (int i = 0; i < 300; i++)
            {
                if (hours) h = (h + (up ? 1 : 23)) % 24;
                else m = up ? (m / 5 + 1) * 5 % 60 : (m % 5 == 0 ? (m + 55) % 60 : m / 5 * 5);

                string cand = ScheduleHelper.Format(new TimeSpan(h, m, 0));
                if (cand == slot.Start) return;
                if (_s.Schedule.Any(x => !ReferenceEquals(x, slot) && x.Start == cand)) continue;   // ya hay otra franja a esa hora
                slot.Start = cand;
                SaveSchedule();
                return;
            }
        }

        UIElement Part(string text, bool hours)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var minus = new Button { Style = (Style)FindResource("Btn"), Content = "−", Padding = new Thickness(10, 4, 10, 4), ToolTip = hours ? Loc.T("Una hora menos", "One hour less") : Loc.T("5 minutos menos", "5 minutes less") };
            var plus = new Button { Style = (Style)FindResource("Btn"), Content = "+", Padding = new Thickness(10, 4, 10, 4), ToolTip = hours ? Loc.T("Una hora más", "One hour more") : Loc.T("5 minutos más", "5 minutes more") };
            minus.Click += (_, _) => Move(hours, false);
            plus.Click += (_, _) => Move(hours, true);
            sp.Children.Add(minus);
            sp.Children.Add(new TextBlock
            {
                Text = text,
                Style = (Style)FindResource("RowTitle"),
                Width = 34,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(plus);
            return sp;
        }

        var timePicker = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        timePicker.Children.Add(Part(curH.ToString("00"), true));
        timePicker.Children.Add(new TextBlock
        {
            Text = ":",
            Style = (Style)FindResource("RowTitle"),
            Margin = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        timePicker.Children.Add(Part(curM.ToString("00"), false));
        grid.Children.Add(timePicker);

        // «hasta las HH:mm»
        var lbl = new TextBlock
        {
            Text = range,
            Style = (Style)FindResource("Hint"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0)
        };
        Grid.SetColumn(lbl, 1);
        grid.Children.Add(lbl);

        // Vídeo de la franja (lista desplegable con la biblioteca)
        string name = string.IsNullOrEmpty(slot.Video) ? Loc.T("Elegir vídeo…", "Choose video…")
            : (File.Exists(slot.Video) ? "" : Loc.T("(no encontrado) ", "(not found) ")) + Path.GetFileNameWithoutExtension(slot.Video);
        var pick = new Button
        {
            Style = (Style)FindResource("Btn"),
            Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis },
            Margin = new Thickness(0, 0, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetColumn(pick, 2);

        var list = new StackPanel();
        var box = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            Child = new ScrollViewer { MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list }
        };
        box.SetResourceReference(Border.BackgroundProperty, "Panel");
        box.SetResourceReference(Border.BorderBrushProperty, "Line");
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget = pick,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = box
        };
        popup.Opened += (_, _) => box.Width = Math.Max(260, pick.ActualWidth);
        foreach (var path in _s.Library.ToList())
        {
            var item = new Button
            {
                Style = (Style)FindResource("Btn"),
                Content = new TextBlock { Text = Path.GetFileNameWithoutExtension(path), TextTrimming = TextTrimming.CharacterEllipsis },
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(12, 8, 12, 8)
            };
            item.Click += (_, _) =>
            {
                popup.IsOpen = false;
                slot.Video = path;
                SaveSchedule();
            };
            list.Children.Add(item);
        }
        pick.Click += (_, _) => popup.IsOpen = true;
        grid.Children.Add(pick);

        // Quitar franja
        var del = new Button
        {
            Style = (Style)FindResource("Btn"),
            Content = "✕",
            Padding = new Thickness(13, 8, 13, 8),
            ToolTip = Loc.T("Quitar franja", "Remove slot")
        };
        del.Click += (_, _) =>
        {
            _s.Schedule.Remove(slot);
            SaveSchedule();
        };
        Grid.SetColumn(del, 3);
        grid.Children.Add(del);

        var row = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid
        };
        row.SetResourceReference(Border.BackgroundProperty, "Inset");
        return row;
    }

    // ------------------------------------------------------------------ Organizador de monitores

    private void ResetMonitorLayout_Click(object sender, RoutedEventArgs e)
    {
        _s.MonitorLayout.Clear();
        SettingsService.Save(_s);
        RenderMonitorCanvas();
        if (_s.Monitors == MonitorMode.Span) _m.Rebuild();
    }

    private void RenderMonitorCanvas()
    {
        CardMonitorLayout.Visibility = _s.Monitors == MonitorMode.Span ? Visibility.Visible : Visibility.Collapsed;
        if (_s.Monitors != MonitorMode.Span) return;

        MonitorCanvas.Children.Clear();
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (screens.Length == 0) return;

        var rects = new Dictionary<string, MonitorRect>(screens.Length);
        foreach (var s in screens)
        {
            if (_s.MonitorLayout.TryGetValue(s.DeviceName, out var r) && r.Width > 0 && r.Height > 0)
                rects[s.DeviceName] = r;
            else
                rects[s.DeviceName] = new MonitorRect { X = s.Bounds.X, Y = s.Bounds.Y, Width = s.Bounds.Width, Height = s.Bounds.Height };
        }

        int minX = rects.Values.Min(r => r.X);
        int minY = rects.Values.Min(r => r.Y);
        int maxX = rects.Values.Max(r => r.X + r.Width);
        int maxY = rects.Values.Max(r => r.Y + r.Height);

        double canvasW = MonitorCanvas.ActualWidth > 40 ? MonitorCanvas.ActualWidth : 560;
        double canvasH = MonitorCanvas.Height > 0 ? MonitorCanvas.Height : 150;
        double pad = 14;
        double scale = Math.Min((canvasW - pad * 2) / Math.Max(1, maxX - minX),
                                (canvasH - pad * 2) / Math.Max(1, maxY - minY));
        double offsetX = (canvasW - (maxX - minX) * scale) / 2;
        double offsetY = (canvasH - (maxY - minY) * scale) / 2;

        for (int i = 0; i < screens.Length; i++)
        {
            var scr = screens[i];
            var r = rects[scr.DeviceName];
            double w = Math.Max(44, r.Width * scale);
            double h = Math.Max(32, r.Height * scale);
            double left = offsetX + (r.X - minX) * scale;
            double top = offsetY + (r.Y - minY) * scale;

            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            label.Children.Add(new TextBlock
            {
                Text = $"{i + 1}",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = System.Windows.Media.Brushes.White
            });
            label.Children.Add(new TextBlock
            {
                Text = $"{r.Width}×{r.Height}",
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(160, 168, 190))
            });

            var box = new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1.5),
                Cursor = System.Windows.Input.Cursors.SizeAll,
                Child = label
            };
            box.SetResourceReference(Border.BorderBrushProperty, "Accent");
            box.SetResourceReference(Border.BackgroundProperty, "Chip");

            Canvas.SetLeft(box, left);
            Canvas.SetTop(box, top);

            bool dragging = false;
            Point dragStart = default;
            double startLeft = 0, startTop = 0;

            box.MouseLeftButtonDown += (_, ev) =>
            {
                dragging = true;
                dragStart = ev.GetPosition(MonitorCanvas);
                startLeft = Canvas.GetLeft(box);
                startTop = Canvas.GetTop(box);
                box.CaptureMouse();
                ev.Handled = true;
            };

            box.MouseMove += (_, ev) =>
            {
                if (!dragging) return;
                var pos = ev.GetPosition(MonitorCanvas);
                double nl = Math.Clamp(startLeft + (pos.X - dragStart.X), 0, Math.Max(0, canvasW - w));
                double nt = Math.Clamp(startTop + (pos.Y - dragStart.Y), 0, Math.Max(0, canvasH - h));
                Canvas.SetLeft(box, nl);
                Canvas.SetTop(box, nt);
            };

            box.MouseLeftButtonUp += (_, ev) =>
            {
                if (!dragging) return;
                dragging = false;
                box.ReleaseMouseCapture();

                double finalLeft = Canvas.GetLeft(box);
                double finalTop = Canvas.GetTop(box);
                _s.MonitorLayout[scr.DeviceName] = new MonitorRect
                {
                    X = minX + (int)Math.Round((finalLeft - offsetX) / scale),
                    Y = minY + (int)Math.Round((finalTop - offsetY) / scale),
                    Width = r.Width,
                    Height = r.Height
                };
                SettingsService.Save(_s);
                _m.Rebuild();
                RenderMonitorCanvas();
            };

            MonitorCanvas.Children.Add(box);
        }
    }

    // ------------------------------------------------------------------ General

    private void Exit_Click(object sender, RoutedEventArgs e) => App.Instance.ExitApp();

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SettingsService.Dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            OnError("No se pudo abrir la carpeta: " + ex.Message);
        }
    }
}
