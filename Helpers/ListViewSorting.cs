using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace MediaRecovery.Helpers;

/// <summary>
/// Ordenamiento por columna para todos los ListView con GridView:
/// clic en el encabezado = menor a mayor, segundo clic = mayor a menor.
/// El orden se conserva cuando cambia la lista (filtros, nuevo escaneo).
/// </summary>
public static class ListViewSorting
{
    // Columnas que muestran texto formateado: se ordenan por el valor numérico real
    private static readonly Dictionary<string, string> FormattedToRaw = new()
    {
        ["SizeFormatted"] = "SizeBytes",
        ["DurationFormatted"] = "Duration",
        ["BitrateFormatted"] = "BitrateMbps",
        ["Resolution"] = "ShortSide",
    };

    // Columnas con plantilla (sin DisplayMemberBinding), identificadas por su encabezado
    private static readonly Dictionary<string, string> HeaderToProperty = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Orientación"] = "Orientation",
        [""] = "IsSelected",
    };

    private static readonly DependencyProperty SortPropertyProperty =
        DependencyProperty.RegisterAttached("SortProperty", typeof(string), typeof(ListViewSorting));
    private static readonly DependencyProperty SortDirectionProperty =
        DependencyProperty.RegisterAttached("SortDirection", typeof(ListSortDirection), typeof(ListViewSorting));
    private static readonly DependencyProperty HookedProperty =
        DependencyProperty.RegisterAttached("Hooked", typeof(bool), typeof(ListViewSorting));

    private static readonly string[] Arrows = [" ▲", " ▼"];

    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(ListView), GridViewColumnHeader.ClickEvent, new RoutedEventHandler(OnHeaderClick));
    }

    private static void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView lv || e.OriginalSource is not GridViewColumnHeader header || header.Column == null) return;
        if (header.Role == GridViewColumnHeaderRole.Padding) return;

        string? prop = ResolveProperty(lv, header.Column);
        if (prop == null) return;

        var current = (string?)lv.GetValue(SortPropertyProperty);
        var dir = current == prop && (ListSortDirection)lv.GetValue(SortDirectionProperty) == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;

        lv.SetValue(SortPropertyProperty, prop);
        lv.SetValue(SortDirectionProperty, dir);
        UpdateHeaderArrows(lv, header.Column, dir);
        Apply(lv);

        if (!(bool)lv.GetValue(HookedProperty))
        {
            lv.SetValue(HookedProperty, true);
            DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(ListView))
                .AddValueChanged(lv, (_, _) => lv.Dispatcher.BeginInvoke(() => Apply(lv)));
        }
        e.Handled = true;
    }

    private static string? ResolveProperty(ListView lv, GridViewColumn column)
    {
        if (column.DisplayMemberBinding is Binding b && !string.IsNullOrEmpty(b.Path?.Path))
        {
            string path = b.Path.Path;
            if (FormattedToRaw.TryGetValue(path, out var raw) && HasProperty(lv, raw)) return raw;
            return path;
        }
        string headerText = (column.Header as string ?? string.Empty).Replace(Arrows[0], "").Replace(Arrows[1], "");
        return HeaderToProperty.TryGetValue(headerText, out var p) ? p : null;
    }

    private static bool HasProperty(ListView lv, string name)
    {
        var first = lv.Items.Cast<object>().FirstOrDefault();
        return first == null || first.GetType().GetProperty(name) != null;
    }

    private static void Apply(ListView lv)
    {
        var prop = (string?)lv.GetValue(SortPropertyProperty);
        if (prop == null || lv.ItemsSource == null) return;
        var view = CollectionViewSource.GetDefaultView(lv.ItemsSource);
        if (view == null || !view.CanSort) return;

        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(prop, (ListSortDirection)lv.GetValue(SortDirectionProperty)));
        }
    }

    private static void UpdateHeaderArrows(ListView lv, GridViewColumn active, ListSortDirection dir)
    {
        if (lv.View is not GridView gv) return;
        foreach (var col in gv.Columns)
        {
            if (col.Header is not string text) continue;
            text = text.Replace(Arrows[0], "").Replace(Arrows[1], "");
            col.Header = col == active && text.Length > 0 ? text + Arrows[dir == ListSortDirection.Ascending ? 0 : 1] : text;
        }
    }
}
