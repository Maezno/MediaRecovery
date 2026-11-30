using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MediaRecovery.Services;

/// <summary>Nivel de calidad de la compresión a 1080p.</summary>
public enum CompressionQuality
{
    Alta,
    Equilibrada,
    MaximoAhorro
}

/// <summary>Dónde se guarda el archivo comprimido.</summary>
public enum CompressionOutputMode
{
    MismaCarpetaConSufijo,
    Subcarpeta1080p,
    ReemplazarOriginal
}

/// <summary>Información técnica del stream de video leída con ffprobe.</summary>
public record VideoStreamInfo(
    string Codec,
    string Profile,
    int Width,
    int Height,
    string PixFmt,
    string ColorPrimaries,
    string ColorTransfer,
    string ColorSpace,
    string ColorRange,
    double Duration,
    double Fps,
    bool HasDolbyVision)
{
    public int ShortSide => Math.Min(Width, Height);
    public bool IsTenBit => PixFmt.Contains("10") || PixFmt.Contains("12");
    public bool IsHdr => ColorTransfer is "arib-std-b67" or "smpte2084";
    public string HdrLabel => ColorTransfer switch
    {
        "arib-std-b67" => HasDolbyVision ? "HLG (Dolby Vision)" : "HLG",
        "smpte2084" => HasDolbyVision ? "PQ (Dolby Vision)" : "HDR10 (PQ)",
        _ => "SDR"
    };
}

public record CompressionResult(bool Success, string Message, string? OutputPath, long OutputBytes);

/// <summary>
/// Comprime videos 4K (o mayores) a 1080p conservando contenedor, familia de códec,
/// profundidad de bits y metadatos de color HDR (HLG / PQ). No aplica tonemapping.
/// </summary>
public class VideoCompressionService
{
    private readonly ProcessRunnerService _runner = new();
    private readonly Dictionary<string, bool> _encoderAvailable = new();
    private string _lastEncoderLabel = "CPU";

    /// <summary>
    /// Detecta automáticamente el encoder por hardware disponible: Nvidia (NVENC), AMD Radeon (AMF)
    /// o Intel (Quick Sync). Cada combinación encoder + formato se prueba una sola vez por sesión.
    /// </summary>
    private async Task<string?> ResolveGpuEncoderAsync(bool hevc, bool tenBit, CancellationToken ct)
    {
        string codec = hevc ? "hevc" : "h264";
        foreach (var vendor in new[] { "nvenc", "amf", "qsv" })
        {
            string enc = $"{codec}_{vendor}";
            string pix = tenBit ? "p010le" : (vendor == "qsv" ? "nv12" : "yuv420p");
            string key = enc + "|" + pix;
            if (!_encoderAvailable.TryGetValue(key, out bool ok))
                _encoderAvailable[key] = ok = await TestEncoderAsync(enc, pix, ct);
            if (ok) return enc;
        }
        return null;
    }

    public const int TargetShortSide = 1080;

    // ───────────── Análisis ─────────────

    public static async Task<VideoStreamInfo?> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        var res = await ProcessRunnerService.CaptureAsync("ffprobe",
            "-v error -select_streams v:0 " +
            "-show_entries stream=codec_name,profile,width,height,pix_fmt,color_primaries,color_transfer,color_space,color_range,avg_frame_rate:stream_side_data=side_data_type:format=duration " +
            $"-of json \"{filePath}\"", ct);

        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut)) return null;

        try
        {
            using var doc = JsonDocument.Parse(res.StdOut);
            var root = doc.RootElement;
            if (!root.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0) return null;
            var s = streams[0];

            string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : string.Empty;
            int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out int i) ? i : 0;

            bool dv = false;
            if (s.TryGetProperty("side_data_list", out var sdl))
            {
                foreach (var sd in sdl.EnumerateArray())
                {
                    if (Str(sd, "side_data_type").Contains("DOVI", StringComparison.OrdinalIgnoreCase) ||
                        Str(sd, "side_data_type").Contains("Dolby", StringComparison.OrdinalIgnoreCase))
                        dv = true;
                }
            }

            double duration = 0;
            if (root.TryGetProperty("format", out var fmt))
                double.TryParse(Str(fmt, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);

            double fps = 30;
            string rate = Str(s, "avg_frame_rate");
            var parts = rate.Split('/');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) && den > 0 && num > 0)
                fps = num / den;

            return new VideoStreamInfo(
                Str(s, "codec_name").ToLowerInvariant(),
                Str(s, "profile"),
                Int(s, "width"),
                Int(s, "height"),
                Str(s, "pix_fmt"),
                Str(s, "color_primaries"),
                Str(s, "color_transfer"),
                Str(s, "color_space"),
                Str(s, "color_range"),
                duration,
                fps,
                dv);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Indica si el video necesita reducción (lado corto mayor a 1080).</summary>
    public static bool NeedsDownscale(VideoStreamInfo info) => info.ShortSide > TargetShortSide;

    /// <summary>Estimación aproximada del tamaño resultante en bytes.</summary>
    public static long EstimateOutputBytes(VideoStreamInfo info, long originalBytes, CompressionQuality quality)
    {
        if (!NeedsDownscale(info)) return originalBytes;

        double pixelRatio = (1920.0 * 1080.0) / Math.Max(1.0, (double)info.Width * info.Height);

        if (info.Codec == "prores")
        {
            int srcProfile = ProResProfileIndex(info.Profile);
            int dstProfile = TargetProResProfile(srcProfile, quality);
            double profileRatio = ProResRelativeBitrate(dstProfile) / ProResRelativeBitrate(srcProfile);
            return (long)(originalBytes * pixelRatio * profileRatio);
        }

        // Bitrate objetivo aproximado para 1080p según calidad (escalado por fps sobre 30)
        double mbps = quality switch
        {
            CompressionQuality.Alta => 22,
            CompressionQuality.Equilibrada => 14,
            _ => 8
        };
        if (info.IsHdr) mbps *= 1.15;
        mbps *= Math.Clamp(info.Fps / 30.0, 0.8, 2.0);

        long estimated = info.Duration > 0 ? (long)(info.Duration * mbps * 1_000_000 / 8) : (long)(originalBytes * 0.35);
        return Math.Min(estimated, (long)(originalBytes * 0.9));
    }

    // ───────────── ProRes helpers ─────────────

    // Índices de perfil de prores_ks: 0 Proxy, 1 LT, 2 Standard, 3 HQ, 4 4444, 5 4444 XQ
    private static int ProResProfileIndex(string profile)
    {
        string p = profile.ToLowerInvariant();
        if (p.Contains("xq")) return 5;
        if (p.Contains("4444")) return 4;
        if (p.Contains("hq")) return 3;
        if (p.Contains("lt")) return 1;
        if (p.Contains("proxy")) return 0;
        return 2;
    }

    private static int TargetProResProfile(int src, CompressionQuality q) => q switch
    {
        CompressionQuality.Alta => src,
        CompressionQuality.Equilibrada => src >= 4 ? 3 : Math.Min(src, 2),
        _ => Math.Min(src, 1)
    };

    private static double ProResRelativeBitrate(int profile) => profile switch
    {
        0 => 45, 1 => 102, 2 => 147, 3 => 220, 4 => 330, _ => 500
    };

    // ───────────── Codificación ─────────────

    private async Task<bool> TestEncoderAsync(string encoder, string pixFmt, CancellationToken ct)
    {
        try
        {
            var res = await ProcessRunnerService.CaptureAsync("ffmpeg",
                $"-hide_banner -loglevel error -f lavfi -i nullsrc=s=1920x1080 -t 0.1 -pix_fmt {pixFmt} -c:v {encoder} -f null -", ct);
            return res.ExitCode == 0;
        }
        catch { return false; }
    }

    public static string BuildOutputPath(string input, CompressionOutputMode mode)
    {
        string dir = Path.GetDirectoryName(input) ?? ".";
        string name = Path.GetFileNameWithoutExtension(input);
        string ext = Path.GetExtension(input);

        return mode switch
        {
            CompressionOutputMode.Subcarpeta1080p => Path.Combine(dir, "1080p", name + ext),
            CompressionOutputMode.ReemplazarOriginal => Path.Combine(dir, $"{name}.__1080p_tmp{ext}"),
            _ => Path.Combine(dir, $"{name}_1080p{ext}")
        };
    }

    /// <summary>
    /// Comprime un archivo a 1080p. Devuelve el resultado con la ruta final.
    /// </summary>
    public async Task<CompressionResult> CompressAsync(
        string input,
        CompressionQuality quality,
        CompressionOutputMode outputMode,
        bool useGpu,
        Action<string>? onLog = null,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        var info = await ProbeAsync(input, ct);
        if (info == null) return new(false, "No se pudo leer el video con ffprobe.", null, 0);
        if (!NeedsDownscale(info)) return new(false, $"Omitido: ya es {info.Width}×{info.Height} (≤1080p).", null, 0);

        string output = BuildOutputPath(input, outputMode);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        if (File.Exists(output) && outputMode != CompressionOutputMode.ReemplazarOriginal)
        {
            // Si el 1080p existente quedó incompleto (p. ej. se cerró la app a mitad), se descarta y se rehace
            var existing = await ProbeAsync(output, ct);
            bool complete = existing != null && existing.Duration > 0 &&
                            (info.Duration <= 0 || Math.Abs(existing.Duration - info.Duration) <= Math.Max(0.5, info.Duration * 0.01));
            if (complete)
                return new(false, $"Omitido: ya existe {Path.GetFileName(output)}.", null, 0);

            onLog?.Invoke($"[Incompleto] {Path.GetFileName(output)} estaba cortado o dañado: se descarta y se vuelve a comprimir.");
            TryDelete(output);
        }

        // Comprobar espacio libre en el disco de destino (estimación + 10% de margen)
        long originalBytes = new FileInfo(input).Length;
        long needed = (long)(EstimateOutputBytes(info, originalBytes, quality) * 1.1);
        long free = GetFreeBytes(output);
        if (free >= 0 && free < needed)
            return new(false, $"{DiskFullPrefix} se necesitan ~{needed / 1048576.0:F0} MB y quedan {free / 1048576.0:F0} MB libres en {Path.GetPathRoot(output)}", null, 0);

        if (info.HasDolbyVision)
            onLog?.Invoke($"[Aviso] {Path.GetFileName(input)} tiene Dolby Vision: se conserva la capa base {info.HdrLabel}, la metadata dinámica DV se pierde al recodificar.");

        bool gpu = useGpu;
        string? error = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string args = await BuildArgumentsAsync(input, output, info, quality, gpu, ct);
            onLog?.Invoke($"[Inicio] {Path.GetFileName(input)} — {info.Codec.ToUpperInvariant()} {info.Width}×{info.Height} {info.HdrLabel} → 1080p ({_lastEncoderLabel})");

            bool diskFull = false;
            int exit = await RunFfmpegAsync(args, info.Duration, l => { if (l.Contains("No space left", StringComparison.OrdinalIgnoreCase)) diskFull = true; onLog?.Invoke(l); }, onProgress, ct);
            if (ct.IsCancellationRequested)
            {
                TryDelete(output);
                return new(false, "Cancelado.", null, 0);
            }
            if (exit == 0) { error = null; break; }

            error = $"ffmpeg terminó con código {exit}.";
            TryDelete(output);
            if (diskFull || exit == -28)
                return new(false, $"{DiskFullPrefix} no queda espacio libre en {Path.GetPathRoot(output)}", null, 0);
            if (gpu && info.Codec != "prores" && _lastEncoderLabel != "CPU")
            {
                onLog?.Invoke($"[GPU] Falló {_lastEncoderLabel}, reintentando por CPU...");
                gpu = false;
                continue;
            }
            break;
        }

        if (error != null) return new(false, error, null, 0);

        // Verificación del resultado: duración similar y video legible
        var outInfo = await ProbeAsync(output, ct);
        if (outInfo == null || (info.Duration > 0 && Math.Abs(outInfo.Duration - info.Duration) > Math.Max(0.5, info.Duration * 0.01)))
        {
            TryDelete(output);
            return new(false, "La verificación del archivo resultante falló (duración distinta o ilegible). Original intacto.", null, 0);
        }

        // Nunca dejar un "comprimido" que no ahorre al menos un 10 %
        long outBytes = new FileInfo(output).Length;
        if (outBytes >= originalBytes * 0.9)
        {
            TryDelete(output);
            return new(false, $"Omitido: el resultado ({outBytes / 1048576.0:F0} MB) no era más liviano que el original ({originalBytes / 1048576.0:F0} MB); se descartó.", null, 0);
        }

        // Conservar fechas del original
        try
        {
            File.SetCreationTime(output, File.GetCreationTime(input));
            File.SetLastWriteTime(output, File.GetLastWriteTime(input));
        }
        catch { }

        string finalPath = output;
        if (outputMode == CompressionOutputMode.ReemplazarOriginal)
        {
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    input,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                File.Move(output, input);
                finalPath = input;
            }
            catch (Exception ex)
            {
                return new(false, $"Comprimido en {Path.GetFileName(output)}, pero no se pudo reemplazar el original: {ex.Message}", output, new FileInfo(output).Length);
            }
        }

        return new(true, "OK", finalPath, new FileInfo(finalPath).Length);
    }

    private async Task<string> BuildArgumentsAsync(string input, string output, VideoStreamInfo info, CompressionQuality quality, bool gpu, CancellationToken ct)
    {
        // Escala por el lado corto a 1080 (ffmpeg aplica la rotación automáticamente antes del filtro)
        string scale = "scale='if(gt(iw,ih),-2,1080)':'if(gt(iw,ih),1080,-2)':flags=lanczos";

        // Etiquetas de color (HDR HLG/PQ, BT.2020) re-aplicadas tras el escalado con setparams,
        // ya que el filtro de escala no garantiza propagarlas al encoder.
        var colorParams = new List<string>();
        static bool Known(string v) => !string.IsNullOrEmpty(v) && v != "unknown" && v != "reserved";
        if (Known(info.ColorPrimaries)) colorParams.Add($"color_primaries={info.ColorPrimaries}");
        if (Known(info.ColorTransfer)) colorParams.Add($"color_trc={info.ColorTransfer}");
        if (Known(info.ColorSpace)) colorParams.Add($"colorspace={info.ColorSpace}");
        if (info.ColorRange is "tv" or "pc") colorParams.Add($"range={info.ColorRange}");
        string setParams = colorParams.Count > 0 ? ",setparams=" + string.Join(":", colorParams) : string.Empty;
        string color = string.Empty;

        string video;
        if (info.Codec == "prores")
        {
            int profile = TargetProResProfile(ProResProfileIndex(info.Profile), quality);
            string pix = profile >= 4 ? (info.PixFmt.StartsWith("yuva") ? "yuva444p10le" : "yuv444p10le") : "yuv422p10le";
            video = $"-vf \"{scale},format={pix}{setParams}\" -c:v prores_ks -profile:v {profile} -vendor apl0 -pix_fmt {pix}";
        }
        else
        {
            bool tenBit = info.IsTenBit || info.IsHdr;
            bool useHevc = info.Codec == "hevc" || tenBit || info.Codec != "h264";
            int cq = quality switch { CompressionQuality.Alta => 20, CompressionQuality.Equilibrada => 23, _ => 26 };
            int maxMbps = quality switch { CompressionQuality.Alta => 40, CompressionQuality.Equilibrada => 25, _ => 15 };
            // Tope relativo al bitrate real del original: 1080p tiene 1/4 de los píxeles de 4K, así que
            // ~45/35/25 % del bitrate original alcanza. Evita que archivos muy comprimidos (iPhone) salgan más pesados.
            double srcKbps = 0;
            try { if (info.Duration > 0) srcKbps = new FileInfo(input).Length * 8.0 / 1000.0 / info.Duration; } catch { }
            double factor = quality switch { CompressionQuality.Alta => 0.45, CompressionQuality.Equilibrada => 0.35, _ => 0.25 };
            int maxK = maxMbps * 1000;
            if (srcKbps > 0) maxK = (int)Math.Clamp(srcKbps * factor * 1.4, 2000, maxK);
            int targetK = srcKbps > 0 ? (int)Math.Clamp(srcKbps * factor, 1500, maxK) : maxK / 2;

            string? gpuEnc = gpu ? await ResolveGpuEncoderAsync(useHevc, tenBit, ct) : null;
            _lastEncoderLabel = gpuEnc switch
            {
                null => "CPU",
                _ when gpuEnc.EndsWith("_nvenc") => "GPU Nvidia NVENC",
                _ when gpuEnc.EndsWith("_amf") => "GPU AMD AMF",
                _ => "GPU Intel Quick Sync"
            };

            string pix = tenBit ? (gpuEnc != null ? "p010le" : "yuv420p10le") : (gpuEnc?.EndsWith("_qsv") == true ? "nv12" : "yuv420p");
            string rc = $"-b:v 0 -maxrate {maxK}k -bufsize {maxK * 2}k";

            if (gpuEnc != null && gpuEnc.EndsWith("_amf"))
            {
                // AMD: QP constante (misma escala que el CQ de NVENC), preset de máxima calidad
                string prof = useHevc ? (tenBit ? "-profile:v main10" : "-profile:v main") : "-profile:v high";
                video = $"-vf \"{scale},format={pix}{setParams}\" -c:v {gpuEnc} {prof} -usage transcoding -quality quality -rc hqvbr -b:v {targetK}k -maxrate {maxK}k -bufsize {maxK * 2}k" +
                        (useHevc ? "" : " -bf 3");
            }
            else if (gpuEnc != null && gpuEnc.EndsWith("_qsv"))
            {
                string prof = useHevc ? (tenBit ? "-profile:v main10" : "-profile:v main") : "-profile:v high";
                video = $"-vf \"{scale},format={pix}{setParams}\" -c:v {gpuEnc} {prof} -preset veryslow -global_quality {cq} -maxrate {maxK}k -bufsize {maxK * 2}k";
            }
            else if (gpuEnc != null)
            {
                string enc = gpuEnc;
                string prof = useHevc ? (tenBit ? "-profile:v main10" : "-profile:v main") : "-profile:v high";
                video = $"-vf \"{scale},format={pix}{setParams}\" -c:v {enc} {prof} -preset p7 -tune hq -rc vbr -cq {cq} {rc} -spatial-aq 1 -temporal-aq 1 -rc-lookahead 32 -bf 3";
            }
            else if (useHevc)
            {
                int crf = cq - 1;
                string hdrParams = info.IsHdr ? (info.ColorTransfer == "smpte2084" ? ":hdr10-opt=1:repeat-headers=1" : ":repeat-headers=1") : string.Empty;
                video = $"-vf \"{scale},format={pix}{setParams}\" -c:v libx265 -preset slow -crf {crf} -profile:v {(tenBit ? "main10" : "main")} -x265-params \"log-level=error:vbv-maxrate={maxK}:vbv-bufsize={maxK * 2}{hdrParams}\"";
            }
            else
            {
                video = $"-vf \"{scale},format={pix}{setParams}\" -c:v libx264 -preset slow -crf {cq - 2} -profile:v high -maxrate {maxK}k -bufsize {maxK * 2}k";
            }

            if (useHevc) video += " -tag:v hvc1";
        }

        string ext = Path.GetExtension(output).ToLowerInvariant();
        string movflags = ext is ".mov" or ".mp4" or ".m4v" ? " -movflags +faststart+use_metadata_tags" : string.Empty;

        return $"-hide_banner -y -nostats -progress pipe:1 -i \"{input}\" " +
               $"-map 0:v:0 {await BuildAudioMapsAsync(input, ct)} -map_metadata 0 -map_chapters 0 " +
               $"{video}{color} -c:a copy{movflags} \"{output}\"";
    }

    private async Task<int> RunFfmpegAsync(string args, double duration, Action<string>? onLog, Action<double>? onProgress, CancellationToken ct)
    {
        return await _runner.RunAsync("ffmpeg", args,
            onOutputLine: line =>
            {
                if (duration > 0 && line.StartsWith("out_time_us=") &&
                    long.TryParse(line.AsSpan("out_time_us=".Length), out long us) && us > 0)
                {
                    onProgress?.Invoke(Math.Clamp(us / 1_000_000.0 / duration * 100.0, 0, 100));
                }
            },
            onErrorLine: line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                if (line.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed", StringComparison.OrdinalIgnoreCase))
                    onLog?.Invoke(line.Trim());
            },
            cancellationToken: ct);
    }

    /// <summary>
    /// Mapea las pistas de audio a copiar. Se omite el audio espacial de Apple (APAC, iPhone 16+):
    /// solo lo reproducen dispositivos Apple y en Windows (MPC-HC, VLC, Premiere) da error de códec.
    /// La pista AAC estéreo que el iPhone graba junto a ella se conserva intacta.
    /// </summary>
    private static async Task<string> BuildAudioMapsAsync(string input, CancellationToken ct)
    {
        try
        {
            var res = await ProcessRunnerService.CaptureAsync("ffprobe",
                $"-v error -select_streams a -show_entries stream=index,codec_name,codec_tag_string -of csv=p=0 \"{input}\"", ct);
            if (res.ExitCode != 0) return "-map 0:a?";

            var maps = new List<string>();
            foreach (var line in res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length < 2 || !int.TryParse(parts[0], out int idx)) continue;
                bool isApac = parts[1].Contains("apac", StringComparison.OrdinalIgnoreCase) ||
                              (parts.Length > 2 && parts[2].Contains("apac", StringComparison.OrdinalIgnoreCase));
                if (!isApac) maps.Add($"-map 0:{idx}");
            }
            return maps.Count > 0 ? string.Join(" ", maps) : string.Empty;
        }
        catch { return "-map 0:a?"; }
    }

    public const string DiskFullPrefix = "Disco lleno:";

    private static long GetFreeBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return root != null ? new DriveInfo(root).AvailableFreeSpace : -1;
        }
        catch { return -1; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
