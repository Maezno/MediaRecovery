using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MediaRecovery.Services;

namespace MediaRecovery.Services;

public enum HardwareGpuChoice
{
    Auto,
    Nvidia,
    Amd,
    Cpu
}

public enum DeinterlaceMode
{
    Deinterlace25p,  // Recomendado para ProRes Blackmagic (yadif=mode=0:parity=auto:deint=all)
    Auto,            // Solo si se detectan cuadros entrelazados (yadif=mode=0:parity=auto:deint=interlaced)
    Progressive,     // No tocar metraje
    Deinterlace50p   // Doble de cuadros (yadif=mode=1:parity=auto:deint=all)
}

public record ConversionJob(
    string InputPath,
    string OutputPath,
    string Codec = "h264",
    int BitrateMbps = 25,
    HardwareGpuChoice Gpu = HardwareGpuChoice.Auto,
    DeinterlaceMode Deint = DeinterlaceMode.Deinterlace25p,
    bool IncludeAudio = true,
    string Resolution = "original",
    bool UseTimeRange = false,
    string? StartTime = null,
    string? EndTime = null,
    // ── Opciones avanzadas (equivalentes a la versión móvil) ──
    string Container = "auto",          // auto | mp4 | mkv | mov | webm | avi
    string AspectRatio = "original",    // original | 16:9 | 9:16 | 4:3 | 1:1 | 3:2
    bool AspectCrop = false,            // false = franjas negras, true = recortar bordes
    int? Fps = null,                    // null = original
    string AudioCodec = "aac",          // aac | mp3 | opus | copy
    int AudioBitrateKbps = 320,
    string AudioChannels = "mix",       // mix (estéreo V5) | stereo | mono | original
    int? SampleRate = null,             // null = original
    bool AudioOnly = false,
    string AudioOnlyFormat = "mp3"      // mp3 | m4a | opus | flac | wav
);

public class VideoConverterService
{
    private readonly ProcessRunnerService _runner = new();

    public async Task<HardwareGpuChoice> DetectAvailableGpuAsync(CancellationToken cancellationToken = default)
    {
        // Prueba Nvidia NVENC
        if (await TestEncoderAsync("h264_nvenc", cancellationToken))
            return HardwareGpuChoice.Nvidia;

        // Prueba AMD AMF
        if (await TestEncoderAsync("h264_amf", cancellationToken))
            return HardwareGpuChoice.Amd;

        return HardwareGpuChoice.Cpu;
    }

    private static async Task<bool> TestEncoderAsync(string encoder, CancellationToken ct)
    {
        try
        {
            var res = await ProcessRunnerService.CaptureAsync("ffmpeg", $"-hide_banner -loglevel error -f lavfi -i nullsrc=s=1920x1080 -t 0.1 -c:v {encoder} -f null -", ct);
            return res.ExitCode == 0;
        }
        catch { return false; }
    }

    public async Task<int> ConvertVideoAsync(
        ConversionJob job,
        Action<string>? onLog = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        string input = job.InputPath;
        string output = job.OutputPath;
        int bitrate = job.BitrateMbps;
        string bk = $"{bitrate}M";
        string bufk = $"{bitrate * 2}M";

        string codecKey = job.Codec.ToLowerInvariant();
        var (ext, muxer, containerNote) = ResolveContainer(job);
        output = Path.ChangeExtension(output, ext);
        if (containerNote != null) onLog?.Invoke($"[Aviso] {containerNote}");

        bool softwareOnly = job.AudioOnly || codecKey is "prores" or "vp9" or "xvid" or "copy" or "led";
        var chosenGpu = softwareOnly ? HardwareGpuChoice.Cpu : job.Gpu;
        if (chosenGpu == HardwareGpuChoice.Auto)
        {
            chosenGpu = await DetectAvailableGpuAsync(cancellationToken);
            onLog?.Invoke($"[GPU] Detección automática seleccionó: {chosenGpu}");
        }

        // Selección de Encoder y parámetros basados en v5
        string encoder;
        var encOpts = new List<string>();

        if (codecKey == "copy")
        {
            encoder = "copy";
        }
        else if (codecKey == "led")
        {
            // Perfil Pantalla LED 3:2: Xvid 576×384 a 2433 kb/s, 30 fps, sin audio
            encoder = "libxvid";
            encOpts.AddRange(new[] { "-vtag", "XVID", "-profile:v", "1", "-level", "3", "-b:v", "2433k", "-maxrate", "2433k", "-bufsize", "4866k",
                                     "-bf", "0", "-flags", "-qpel", "-mbd", "2", "-trellis", "2", "-cmp", "2", "-subcmp", "2" });
        }
        else if (codecKey == "vp9")
        {
            encoder = "libvpx-vp9";
            encOpts.AddRange(new[] { "-b:v", bk, "-maxrate", bk, "-bufsize", bufk, "-deadline", "good", "-cpu-used", "2", "-row-mt", "1" });
        }
        else if (codecKey == "xvid")
        {
            encoder = "libxvid";
            encOpts.AddRange(new[] { "-b:v", bk, "-maxrate", bk, "-bufsize", bufk });
            if (muxer == "avi") encOpts.AddRange(new[] { "-vtag", "XVID" });
        }
        else if (codecKey == "prores")
        {
            encoder = "prores_ks";
            encOpts.AddRange(new[] { "-profile:v", "3", "-vendor", "apl0", "-pix_fmt", "yuv422p10le" });
        }
        else if (job.Codec.Equals("h265", StringComparison.OrdinalIgnoreCase))
        {
            if (chosenGpu == HardwareGpuChoice.Nvidia)
            {
                encoder = "hevc_nvenc";
                encOpts.AddRange(new[] { "-rc", "cbr", "-b:v", bk, "-maxrate", bk, "-bufsize", bufk, "-profile:v", "main", "-preset", "p4", "-tune", "hq" });
            }
            else if (chosenGpu == HardwareGpuChoice.Amd)
            {
                encoder = "hevc_amf";
                encOpts.AddRange(new[] { "-rc", "cbr", "-b:v", bk, "-maxrate", bk, "-bufsize", bufk, "-quality", "speed" });
            }
            else
            {
                encoder = "libx265";
                encOpts.AddRange(new[] { "-b:v", bk, "-maxrate", bk, "-bufsize", bufk, "-preset", "medium", "-x265-params", "nal-hrd=cbr" });
            }
        }
        else // H.264
        {
            if (chosenGpu == HardwareGpuChoice.Nvidia)
            {
                // Lógica de V5 para máxima fidelidad con NVENC
                encoder = "h264_nvenc";
                encOpts.AddRange(new[]
                {
                    "-rc", "cbr",
                    "-b:v", bk,
                    "-maxrate", bk,
                    "-bufsize", bufk,
                    "-profile:v", "high",
                    "-preset", "p4",
                    "-tune", "hq",
                    "-rc-lookahead", "32"
                });
            }
            else if (chosenGpu == HardwareGpuChoice.Amd)
            {
                encoder = "h264_amf";
                encOpts.AddRange(new[]
                {
                    "-rc", "cbr",
                    "-b:v", bk,
                    "-maxrate", bk,
                    "-bufsize", bufk,
                    "-profile:v", "high",
                    "-quality", "speed",
                    "-preanalysis", "false",
                    "-vbaq", "false"
                });
            }
            else
            {
                encoder = "libx264";
                encOpts.AddRange(new[]
                {
                    "-b:v", bk,
                    "-maxrate", bk,
                    "-bufsize", bufk,
                    "-profile:v", "high",
                    "-preset", "medium"
                });
            }
        }

        // Filtro de desentrelazado (yadif de v5)
        var filters = new List<string>();
        string fpsSyncOpts = "";

        switch (job.Deint)
        {
            case DeinterlaceMode.Deinterlace25p:
                filters.Add("yadif=mode=0:parity=auto:deint=all");
                fpsSyncOpts = "-fps_mode cfr -r 25 ";
                break;
            case DeinterlaceMode.Auto:
                filters.Add("yadif=mode=0:parity=auto:deint=interlaced");
                break;
            case DeinterlaceMode.Deinterlace50p:
                // mode=1 duplica a 50 fps; sincronizamos el contenedor a CFR 50 exactos para evitar tirones/stuttering
                filters.Add("yadif=mode=1:parity=auto:deint=all");
                fpsSyncOpts = "-fps_mode cfr -r 50 ";
                break;
            case DeinterlaceMode.Progressive:
            default:
                break;
        }

        if (codecKey == "led")
        {
            // Encaja en 576×384 con franjas negras
            filters.Add("scale=576:384:force_original_aspect_ratio=decrease");
            filters.Add("pad=576:384:(ow-iw)/2:(oh-ih)/2:color=black");
            filters.Add("setsar=1");
            fpsSyncOpts = "-fps_mode cfr -r 30 ";
        }
        else
        {
            string? aspect = AspectFilter(job.AspectRatio, job.AspectCrop);
            if (aspect != null) filters.Add(aspect);

            if (int.TryParse(job.Resolution, out int shortSide) && shortSide > 0)
            {
                // Escala por el lado corto: sirve igual para horizontales y verticales
                filters.Add($"scale='if(gt(iw,ih),-2,{shortSide})':'if(gt(iw,ih),{shortSide},-2)':flags=lanczos");
            }
            else if (!string.IsNullOrWhiteSpace(job.Resolution) && !job.Resolution.Equals("original", StringComparison.OrdinalIgnoreCase))
            {
                filters.Add($"scale={job.Resolution}");
            }
            if (aspect != null) filters.Add("setsar=1");

            if (job.Fps is int fps && fps > 0) fpsSyncOpts = $"-fps_mode cfr -r {fps} ";
        }

        filters.Add(codecKey == "prores" ? "format=yuv422p10le" : "format=yuv420p");

        string vf;
        string videoOpts;
        if (job.AudioOnly)
        {
            vf = string.Empty;
            fpsSyncOpts = string.Empty;
            videoOpts = "-vn -sn -dn -map 0:a:0? ";
        }
        else if (codecKey == "copy")
        {
            // Copia directa: sin filtros ni cambio de cuadros
            vf = string.Empty;
            fpsSyncOpts = string.Empty;
            videoOpts = "-c:v copy ";
        }
        else
        {
            vf = $"-vf \"{string.Join(",", filters)}\" ";
            videoOpts = $"-c:v {encoder} {string.Join(" ", encOpts)} ";
        }

        string audioOpts = BuildAudioOptions(job, codecKey, muxer);

        string timeOpts = "";
        double customCutDuration = 0;
        if (job.UseTimeRange && !string.IsNullOrWhiteSpace(job.StartTime) && !string.IsNullOrWhiteSpace(job.EndTime))
        {
            timeOpts = $"-ss {job.StartTime} -to {job.EndTime} ";
            if (TimeSpan.TryParse(job.StartTime, out var tsStart) && TimeSpan.TryParse(job.EndTime, out var tsEnd))
            {
                customCutDuration = Math.Max(0, (tsEnd - tsStart).TotalSeconds);
            }
        }

        string movflags = muxer is "mp4" or "mov" or "ipod" ? "-movflags +faststart " : "";
        string fmt = muxer;

        // NOTA TÉCNICA: Colocar timeOpts DESPUÉS de -i garantiza que la cadena de desentrelazado
        // (yadif) decodifique con la cadencia de campos original intacta, evitando la inversión
        // temporal de campos (judder/stuttering) que provoca el seek previo a nivel de demuxer.
        string arguments = $"-y -probesize 100M -analyzeduration 50M -threads 0 -i \"{input}\" "
                         + timeOpts
                         + vf
                         + fpsSyncOpts
                         + videoOpts
                         + audioOpts
                         + movflags
                         + $"-f {fmt} \"{output}\"";

        onLog?.Invoke(job.AudioOnly
            ? $"[Inicio] Extrayendo audio {job.AudioOnlyFormat.ToUpperInvariant()} -> {Path.GetFileName(output)}"
            : $"[Inicio] Codificando con {encoder.ToUpperInvariant()} ({job.Codec.ToUpperInvariant()}, {muxer.ToUpperInvariant()}) -> {Path.GetFileName(output)}");

        // Obtener la duración total real con ffprobe antes de iniciar
        double inputDuration = await ProbeDurationSecondsAsync(input, cancellationToken);
        double totalDurationSeconds = customCutDuration > 0 ? customCutDuration : inputDuration;

        double cutStartSeconds = 0;
        if (job.UseTimeRange && !string.IsNullOrWhiteSpace(job.StartTime) && TimeSpan.TryParse(job.StartTime, out var tsStartParsed))
        {
            cutStartSeconds = tsStartParsed.TotalSeconds;
        }

        var durationRegex = new Regex(@"Duration:\s+(\d+):(\d+):([\d\.]+)");
        var timeRegex = new Regex(@"time=(\d+):(\d+):([\d\.]+)");
        var fpsRegex = new Regex(@"fps=\s*([\d\.]+)");

                int exitCode = await _runner.RunAsync(
            "ffmpeg",
            arguments,
            onOutputLine: line =>
            {
                LogFiltered(line);
                ProcessProgress(line);
            },
            onErrorLine: line =>
            {
                LogFiltered(line);
                ProcessProgress(line);
            },
            cancellationToken: cancellationToken);

        // Fallback automático por software si la aceleración por hardware (GPU) falla y la tarea no fue cancelada
        if (exitCode != 0 && !cancellationToken.IsCancellationRequested && chosenGpu != HardwareGpuChoice.Cpu && !softwareOnly)
        {
            onLog?.Invoke($"[GPU] La codificación con aceleración {chosenGpu} falló (código {exitCode}). Reintentando automáticamente con procesamiento por CPU (software)...");
            var cpuJob = job with { Gpu = HardwareGpuChoice.Cpu };
            return await ConvertVideoAsync(cpuJob, onLog, onProgress, cancellationToken);
        }

        return exitCode;
        void LogFiltered(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            // Omitir líneas periódicas de telemetría ya representadas en la barra de estado y progreso
            if (line.Contains("frame=") || line.Contains("size=") || line.Contains("bitrate=") || line.Contains("speed=")) return;
            
            // Omitir banners informativos de compilación y librerías de FFmpeg
            if (line.StartsWith("ffmpeg version") || line.StartsWith("  built with") || line.StartsWith("  configuration:") || line.StartsWith("  lib")) return;

            // Mantener avisos relevantes, errores o cambios de estado
            if (line.Contains("Error", StringComparison.OrdinalIgnoreCase) || 
                line.Contains("Warning", StringComparison.OrdinalIgnoreCase) || 
                line.Contains("fail", StringComparison.OrdinalIgnoreCase) || line.Contains("invalid", StringComparison.OrdinalIgnoreCase) || line.Contains("cannot", StringComparison.OrdinalIgnoreCase) || line.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Stream #") ||
                line.Contains("Input #") ||
                line.Contains("Output #"))
            {
                onLog?.Invoke(line.Trim());
            }
        }

        void ProcessProgress(string line)
        {
            if (totalDurationSeconds <= 0)
            {
                var dMatch = durationRegex.Match(line);
                if (dMatch.Success &&
                    double.TryParse(dMatch.Groups[1].Value, out double h) &&
                    double.TryParse(dMatch.Groups[2].Value, out double m) &&
                    double.TryParse(dMatch.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture, out double s))
                {
                    totalDurationSeconds = h * 3600 + m * 60 + s;
                }
            }

            if (line.Contains("frame=") && totalDurationSeconds > 0)
            {
                var tMatch = timeRegex.Match(line);
                if (tMatch.Success &&
                    double.TryParse(tMatch.Groups[1].Value, out double h) &&
                    double.TryParse(tMatch.Groups[2].Value, out double m) &&
                    double.TryParse(tMatch.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture, out double s))
                {
                    double rawTime = h * 3600 + m * 60 + s;
                    
                    // Si se usó corte con -ss después de -i, FFmpeg puede reportar el timestamp absoluto o relativo.
                    // Si rawTime >= cutStartSeconds y estamos cortando, el avance relativo dentro del corte es (rawTime - cutStartSeconds)
                    double processedSeconds = rawTime;
                    if (job.UseTimeRange && cutStartSeconds > 0 && rawTime >= cutStartSeconds)
                    {
                        processedSeconds = rawTime - cutStartSeconds;
                    }

                    double pct = Math.Clamp((processedSeconds / totalDurationSeconds) * 100.0, 0, 99.9);

                    string fpsStr = "0";
                    var fpsMatch = fpsRegex.Match(line);
                    if (fpsMatch.Success) fpsStr = fpsMatch.Groups[1].Value;

                    // Cálculo de tiempo restante estimado (ETA)
                    string etaText = "";
                    if (double.TryParse(fpsStr, System.Globalization.CultureInfo.InvariantCulture, out double currentFps) && currentFps > 0)
                    {
                        double remainingSec = Math.Max(0, totalDurationSeconds - processedSeconds);
                        // Suponiendo 25 o 50 fps base para el flujo de video procesado por segundo
                        double targetFps = job.Deint == DeinterlaceMode.Deinterlace50p ? 50.0 : 25.0;
                        double speedRatio = currentFps / targetFps;
                        if (speedRatio > 0.05)
                        {
                            double etaSeconds = remainingSec / speedRatio;
                            etaText = $" | Restante: ~{FormatTime(etaSeconds)}";
                        }
                    }

                    onProgress?.Invoke(pct, $"{pct:0.0}% | fps: {fpsStr} | {FormatTime(processedSeconds)} / {FormatTime(totalDurationSeconds)}{etaText}");
                }
            }
        }
    }

    // ───────────── Opciones avanzadas ─────────────

    /// <summary>Contenedores compatibles con cada códec de video.</summary>
    private static readonly Dictionary<string, string[]> ContainerCodecs = new()
    {
        ["mp4"] = ["h264", "h265", "copy"],
        ["mov"] = ["h264", "h265", "prores", "copy"],
        ["mkv"] = ["h264", "h265", "prores", "vp9", "xvid", "copy"],
        ["webm"] = ["vp9", "copy"],
        ["avi"] = ["xvid", "h264", "led", "copy"],
    };

    private static string DefaultContainer(string codecKey) => codecKey switch
    {
        "prores" => "mov",
        "vp9" => "webm",
        "xvid" or "led" => "avi",
        _ => "mp4"
    };

    /// <summary>Extensión, muxer de ffmpeg y aviso (si se tuvo que corregir una combinación incompatible).</summary>
    public static (string Ext, string Muxer, string? Note) ResolveContainer(ConversionJob job)
    {
        if (job.AudioOnly)
        {
            return job.AudioOnlyFormat.ToLowerInvariant() switch
            {
                "m4a" => (".m4a", "ipod", null),
                "opus" => (".opus", "opus", null),
                "flac" => (".flac", "flac", null),
                "wav" => (".wav", "wav", null),
                _ => (".mp3", "mp3", null)
            };
        }

        string codecKey = job.Codec.ToLowerInvariant();
        string container = job.Container.ToLowerInvariant();
        string? note = null;
        if (container == "auto" || !ContainerCodecs.ContainsKey(container)) container = DefaultContainer(codecKey);
        else if (!ContainerCodecs[container].Contains(codecKey))
        {
            string fixedC = DefaultContainer(codecKey);
            note = $"{container.ToUpperInvariant()} no admite {codecKey.ToUpperInvariant()}; se usa {fixedC.ToUpperInvariant()}.";
            container = fixedC;
        }
        string muxer = container == "mkv" ? "matroska" : container;
        return ("." + container, muxer, note);
    }

    /// <summary>Lleva el video a la proporción elegida con franjas negras o recortando bordes (medidas pares).</summary>
    private static string? AspectFilter(string aspect, bool crop)
    {
        var parts = aspect.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h) || w <= 0 || h <= 0) return null;
        string r = $"{w}/{h}", q = $"{h}/{w}";
        return crop
            ? $"crop='trunc(min(iw,ih*{r})/2)*2':'trunc(min(ih,iw*{q})/2)*2'"
            : $"pad='ceil(max(iw,ih*{r})/2)*2':'ceil(max(ih,iw*{q})/2)*2':'(ow-iw)/2':'(oh-ih)/2':color=black";
    }

    private const string StereoMixFilter = "-af \"pan=stereo|c0=0.5*c0+0.5*c2+0.5*c4+0.5*c6|c1=0.5*c1+0.5*c3+0.5*c5+0.5*c7\" ";

    private static string BuildAudioOptions(ConversionJob job, string codecKey, string muxer)
    {
        var sb = new StringBuilder();
        string channels(string mixDefault) => job.AudioChannels.ToLowerInvariant() switch
        {
            "mono" => "-ac 1 ",
            "stereo" => "-ac 2 ",
            "original" => "",
            _ => mixDefault
        };

        if (job.AudioOnly)
        {
            string fmt = job.AudioOnlyFormat.ToLowerInvariant();
            (string enc, bool lossless) = fmt switch
            {
                "m4a" => ("aac", false),
                "opus" => ("libopus", false),
                "flac" => ("flac", true),
                "wav" => ("pcm_s16le", true),
                _ => ("libmp3lame", false)
            };
            sb.Append($"-c:a {enc} ");
            if (!lossless) sb.Append($"-b:a {job.AudioBitrateKbps}k ");
            sb.Append(channels("-ac 2 "));
            int? rate = job.SampleRate;
            if (fmt == "opus") rate = 48000; // Opus solo admite 48/24/16/12/8 kHz
            if (rate is int r) sb.Append($"-ar {r} ");
            if (fmt == "mp3") sb.Append("-id3v2_version 3 ");
            return sb.ToString();
        }

        if (!job.IncludeAudio || codecKey == "led") return "-an ";

        string a = job.AudioCodec.ToLowerInvariant();
        // Ajustes de compatibilidad del contenedor
        if (muxer == "webm" && a is not ("opus" or "copy")) a = "opus";
        if (muxer == "avi" && a == "opus") a = "mp3";
        if (muxer == "mov" && a == "opus") a = "aac";

        if (a == "copy") return "-c:a copy ";

        string encName = a switch { "mp3" => "libmp3lame", "opus" => "libopus", _ => "aac" };
        sb.Append($"-c:a {encName} -b:a {job.AudioBitrateKbps}k ");
        string ch = channels("-ac 2 " + StereoMixFilter);
        sb.Append(ch);
        int? sr = a == "opus" ? 48000 : job.SampleRate;
        if (sr is int s2) sb.Append($"-ar {s2} ");
        return sb.ToString();
    }

    private static string FormatTime(double totalSeconds)
    {
        if (totalSeconds < 0 || double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds)) return "00:00";
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    public record ScanTypeInfo(string Codec, string FieldOrder, bool IsInterlaced, string Method);

    /// <summary>
    /// Detecta si el video es entrelazado o progresivo.
    /// 1) Lee field_order del stream con ffprobe (rápido).
    /// 2) Si es desconocido, analiza ~300 cuadros con el filtro idet de ffmpeg.
    /// </summary>
    public static async Task<ScanTypeInfo?> DetectScanTypeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        try
        {
            string probe = await RunCaptureAsync("ffprobe",
                $"-v error -select_streams v:0 -show_entries stream=codec_name,field_order -of default=noprint_wrappers=1 \"{filePath}\"",
                captureStdErr: false, cancellationToken);

            string codec = "", fieldOrder = "";
            foreach (var raw in probe.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("codec_name=")) codec = line[11..];
                else if (line.StartsWith("field_order=")) fieldOrder = line[12..];
            }

            if (string.IsNullOrEmpty(codec)) return null;

            if (fieldOrder is "tt" or "bb" or "tb" or "bt")
                return new ScanTypeInfo(codec, fieldOrder, true, "metadatos");
            if (fieldOrder == "progressive")
                return new ScanTypeInfo(codec, fieldOrder, false, "metadatos");

            // Metadato ausente: análisis real de cuadros con idet
            string idet = await RunCaptureAsync("ffmpeg",
                $"-hide_banner -nostats -i \"{filePath}\" -map 0:v:0 -frames:v 300 -vf idet -an -f null -",
                captureStdErr: true, cancellationToken);

            var m = Regex.Match(idet, @"Multi frame detection:\s*TFF:\s*(\d+)\s*BFF:\s*(\d+)\s*Progressive:\s*(\d+)");
            if (m.Success)
            {
                long tff = long.Parse(m.Groups[1].Value), bff = long.Parse(m.Groups[2].Value), prog = long.Parse(m.Groups[3].Value);
                bool interlaced = (tff + bff) > prog;
                string fo = interlaced ? (tff >= bff ? "tt" : "bb") : "progressive";
                return new ScanTypeInfo(codec, fo, interlaced, "análisis idet");
            }

            return new ScanTypeInfo(codec, "unknown", false, "indeterminado");
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> RunCaptureAsync(string exe, string args, bool captureStdErr, CancellationToken ct)
    {
        var res = await ProcessRunnerService.CaptureAsync(exe, args, ct);
        return captureStdErr ? res.StdErr : res.StdOut;
    }

    private static async Task<double> ProbeDurationSecondsAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var res = await ProcessRunnerService.CaptureAsync("ffprobe", $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{filePath}\"", ct);
            if (double.TryParse(res.StdOut, System.Globalization.CultureInfo.InvariantCulture, out double dur)) return dur;
        }
        catch { }
        return 0;
    }
}
