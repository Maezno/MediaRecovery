using System.IO;

namespace MediaRecovery.Models;

public class CachedVideoMetadata
{
    public string DeviceModel { get; set; } = "Desconocido";
    public string Orientation { get; set; } = "Horizontal";
    public string Resolution { get; set; } = string.Empty;
    public int Rotation { get; set; }
    public double Duration { get; set; }
    public long SizeBytes { get; set; }
    public DateTime DateModified { get; set; }
}

public abstract class VideoFileItemBase
{
    public required string FilePath { get; init; }
    public string FileName => Path.GetFileName(FilePath);
    public string Directory => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public long SizeBytes { get; set; }
    public double Duration { get; set; }

    public virtual string SizeFormatted => $"{SizeBytes / (1024.0 * 1024.0):F1} MB";

    public virtual string DurationFormatted
    {
        get
        {
            if (Duration <= 0) return "--";
            int totalSec = (int)Math.Round(Duration);
            int m = totalSec / 60;
            int s = totalSec % 60;
            return m > 0 ? $"{m}m {s:02d}s" : $"{s}s";
        }
    }
}

public class VideoMetadataItem : VideoFileItemBase, System.ComponentModel.INotifyPropertyChanged
{
    public string DeviceModel { get; set; } = "Desconocido";
    public string Orientation { get; set; } = "Horizontal";
    public string Resolution { get; set; } = string.Empty;
    public int Rotation { get; set; }
    public DateTime DateModified { get; set; }

    private bool _isSelected;
    private string _compressionStatus = string.Empty;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Marcado para compresión a 1080p.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; Notify(nameof(IsSelected)); } }
    }

    /// <summary>Estado de la compresión (pendiente, en curso, resultado).</summary>
    public string CompressionStatus
    {
        get => _compressionStatus;
        set { if (_compressionStatus != value) { _compressionStatus = value; Notify(nameof(CompressionStatus)); } }
    }

    private string _compressedPath = string.Empty;

    /// <summary>Ruta del archivo 1080p generado a partir de este video (vacío si no se comprimió).</summary>
    public string CompressedPath
    {
        get => _compressedPath;
        set { if (_compressedPath != value) { _compressedPath = value ?? string.Empty; Notify(nameof(CompressedPath)); } }
    }

    /// <summary>Lado corto en píxeles, a partir de la resolución "ancho×alto".</summary>
    public int ShortSide
    {
        get
        {
            var parts = Resolution.Split('×', 'x', 'X');
            if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out int w) && int.TryParse(parts[1].Trim(), out int h))
                return Math.Min(w, h);
            return 0;
        }
    }

    /// <summary>Mayor a 1080p (candidato a compresión).</summary>
    public bool IsAbove1080p => ShortSide > 1080;

    public void RefreshFileInfo(string? newResolution = null)
    {
        if (newResolution != null) { Resolution = newResolution; Notify(nameof(Resolution)); Notify(nameof(IsAbove1080p)); }
        try { SizeBytes = new FileInfo(FilePath).Length; } catch { }
        Notify(nameof(SizeBytes));
        Notify(nameof(SizeFormatted));
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
}

public class DeviceSummaryItem
{
    public required string DeviceModel { get; init; }
    public int VerticalCount { get; set; }
    public int HorizontalCount { get; set; }
    public int TotalCount => VerticalCount + HorizontalCount;
    public string PctVertical => TotalCount > 0 ? $"{Math.Round((double)VerticalCount * 100.0 / TotalCount):0}%" : "0%";
}

public class BrokenVideoItem : VideoFileItemBase
{
    public string ErrorReason { get; set; } = string.Empty;
    public bool IsProResCandidate { get; set; }
}

public class HeavyVideoItem : VideoFileItemBase
{
    public string Codec { get; set; } = string.Empty;
    public double BitrateMbps { get; set; }
    public string Resolution { get; set; } = string.Empty;

    public override string SizeFormatted => $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    public string BitrateFormatted => $"{BitrateMbps:F1} Mbps";
}

public class DuplicateVideoItem : VideoFileItemBase
{
    public DateTime DateModified { get; set; }
    public int GroupId { get; set; }
    public bool IsPrimary { get; set; }
}
