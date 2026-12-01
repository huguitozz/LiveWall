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

    public SamplesDialog(AppSettings settings, List<string> samples)
    {
        InitializeComponent();
        _s = settings;
        _samples = samples;
        if (App.AppIcon != null) Icon = App.AppIcon;
        Closing += (_, e) => e.Cancel = _busy;   // no se puede cerrar a mitad de la copia

        TxtIntro.Text = samples.Count == 1
            ? "¿Quieres añadir un fondo animado de ejemplo para empezar?"
            : $"¿Quieres añadir {samples.Count} fondos animados de ejemplo para empezar?";
        TxtList.Text = string.Join("\n", samples.Select(f => "•  " + Path.GetFileNameWithoutExtension(f)));
    }

    private async void Yes_Click(object sender, RoutedEventArgs e)
    {
        _busy = true;
        BtnYes.IsEnabled = BtnNo.IsEnabled = false;
        BtnYes.Content = "Añadiendo…";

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
        _busy = false;
        Close();
    }

    private void No_Click(object sender, RoutedEventArgs e) => Close();
}
