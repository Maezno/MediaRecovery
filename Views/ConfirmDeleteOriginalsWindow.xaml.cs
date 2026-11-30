using System.Windows;

namespace MediaRecovery.Views;

public record DeleteOriginalRow(string FileName, string OriginalSize, string ConvertedName, string ConvertedSize);

public partial class ConfirmDeleteOriginalsWindow : Window
{
    public ConfirmDeleteOriginalsWindow(IReadOnlyList<DeleteOriginalRow> rows, string totalSize, IReadOnlyList<string> rejected, bool onNetworkDrive)
    {
        InitializeComponent();

        TitleText.Text = $"Se van a borrar {rows.Count} archivos ORIGINALES en 4K ({totalSize})";
        FilesList.ItemsSource = rows;
        ConfirmButtonText.Text = $"Borrar {rows.Count} originales";
        SummaryText.Text = onNetworkDrive
            ? "ATENCIÓN: los archivos están en una carpeta de red. Las carpetas de red NO tienen Papelera de reciclaje: los originales se borrarán DEFINITIVAMENTE y no se podrán recuperar."
            : "Los originales se envían a la Papelera de reciclaje. El espacio en disco se libera recién al vaciarla.";
        if (onNetworkDrive) SummaryText.Foreground = (System.Windows.Media.Brush)FindResource("BrushDanger");

        if (rejected.Count > 0)
        {
            RejectedPanel.Visibility = Visibility.Visible;
            RejectedText.Text = $"Se conservan {rejected.Count} originales que no pasaron la verificación:\n" + string.Join("\n", rejected.Select(r => "• " + r));
        }
    }

    public bool RenameConverted => RenameCheck.IsChecked == true;

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
