using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using LiveWall.Models;
using LiveWall.Services;

namespace LiveWall.Views;

/// <summary>Primer arranque: ofrece importar los fondos de ejemplo que vienen con el instalador.</summary>
public partial class SamplesDialog : Window
{
    private readonly AppSettings _s;
    private readonly List<string> _samples;
    private bool _busy;
    private bool _accepted;

    public SamplesDialog(AppSettings settings, List<string> samples)
    {
        InitializeComponent();
        _s = settings;
        _samples = samples;
        if (App.AppIcon != null) Icon = App.AppIcon;
        Closing += (_, e) => e.Cancel = _busy;   // no se puede cerrar a mitad de la copia
        Closed += (_, _) => { if (!_accepted) SamplesService.DeleteSourceDir(); };

        TxtTitle.Text = Loc.T("¡Bienvenido a LiveWall!", "Welcome to LiveWall!");
        TxtIntro.Text = samples.Count == 1
            ? Loc.T("¿Quieres añadir un fondo animado de ejemplo para empezar?",
                    "Do you want to add a sample live wallpaper to get started?")
            : Loc.T($"¿Quieres añadir {samples.Count} fondos animados de ejemplo para empezar?",
                    $"Do you want to add {samples.Count} sample live wallpapers to get started?");
        TxtList.Text = string.Join("\n", samples.Select(f => "•  " + Path.GetFileNameWithoutExtension(f)));
        TxtNote.Text = Loc.T(
            "Se añaden a tu biblioteca, pero no se pone ninguno de fondo: elige el que quieras. Puedes quitarlos cuando quieras.",
            "They are added to your library, but none is set as wallpaper: choose whichever you like. You can remove them anytime.");
        BtnNo.Content = Loc.T("Ahora no", "Not now");
        BtnYes.Content = Loc.T("Añadir ejemplos", "Add samples");
    }

    private async void Yes_Click(object sender, RoutedEventArgs e)
    {
        _busy = true;
        BtnYes.IsEnabled = BtnNo.IsEnabled = false;
        BtnYes.Content = Loc.T("Añadiendo…", "Adding…");

        List<string> copied;
        try
        {
            copied = await Task.Run(() => SamplesService.CopyAll(_samples));
        }
        catch (Exception ex)
        {
            Logger.Write("Ejemplos: " + ex.Message);
            copied = new List<string>();
        }

        foreach (var path in copied)
            if (!_s.Library.Contains(path, StringComparer.OrdinalIgnoreCase))
                _s.Library.Add(path);   // importados a la biblioteca; no se selecciona ninguno como fondo

        SettingsService.Save(_s);
        _accepted = true;
        _busy = false;
        Close();
    }

    private void No_Click(object sender, RoutedEventArgs e) => Close();
}
