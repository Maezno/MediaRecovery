using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaRecovery.Models;

namespace MediaRecovery.Helpers;

/// <summary>
/// Menú contextual (clic derecho) para cualquier video en las listas: abrir ubicación en el Explorador.
/// </summary>
public static class ListViewContextMenu
{
    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(ListViewItem), UIElement.PreviewMouseRightButtonDownEvent,
            new MouseButtonEventHandler(OnRightClick));
    }

    private static void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListViewItem item || item.DataContext is not VideoFileItemBase video) return;

        item.IsSelected = true;

        var open = new MenuItem { Header = "Abrir ubicación en el Explorador", Icon = MakeIcon("IconFolderOpen") };
        open.Click += (_, _) => OpenLocation(video.FilePath);

        var copy = new MenuItem { Header = "Copiar ruta del archivo", Icon = MakeIcon("IconClipboard") };
        copy.Click += (_, _) => { try { Clipboard.SetText(video.FilePath); } catch { } };

        item.ContextMenu = new ContextMenu { Items = { open, new Separator(), copy } };
    }

    private static object? MakeIcon(string key)
    {
        if (Application.Current.TryFindResource(key) is not System.Windows.Media.Geometry geo) return null;
        var path = new System.Windows.Shapes.Path { Data = geo, Stretch = System.Windows.Media.Stretch.Uniform, Width = 14, Height = 14 };
        path.SetBinding(System.Windows.Shapes.Shape.FillProperty,
            new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(MenuItem), 1) });
        return path;
    }

    private static void OpenLocation(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(Path.GetDirectoryName(path)))
                Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"");
            else
                MessageBox.Show("El archivo ya no existe en esa ubicación.", "No encontrado", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"No se pudo abrir la ubicación: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
