using PaddleOCRSharp;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Perception;

/// <summary>
/// 高精度 OCR（PaddleOCRSharp）：逐字核对/低置信度定位使用。
/// Windows OCR 仍保留为默认 locate 引擎，避免每次截图都加载 Paddle 模型。
/// </summary>
internal sealed class PaddleOcrService : IDisposable
{
    private readonly object _sync = new();
    private PaddleOCREngine? _engine;
    private string _language = "V6_Small";
    private bool _unavailable;
    private string? _reason;
    private int _disposed;

    public bool Available
    {
        get
        {
            lock (_sync)
            {
                EnsureEngine(preferLatin: false);
                return !_unavailable;
            }
        }
    }

    public string? UnavailableReason
    {
        get
        {
            lock (_sync)
            {
                return _reason;
            }
        }
    }

    public List<ScreenTextLine> Read(
        OcrBitmap input,
        string textHint,
        bool preferLatin,
        CancellationToken cancellationToken,
        out string engine,
        out string language,
        string? lang = null,
        string joiner = "space")
    {
        lock (_sync)
        {
            EnsureEngine(preferLatin || IsAsciiOnly(textHint), lang);

            if (_engine is null)
            {
                throw new NotSupportedException(_reason ?? "PaddleOCR 初始化失败");
            }

            engine = "paddleocr";
            language = _language;

            cancellationToken.ThrowIfCancellationRequested();

            byte[] png = PngWriter.Encode(
                input.Bgra, input.Width, input.Height, 1.0, out _, out _);

            OCRResult result;

            try
            {
                result = _engine.DetectText(png);
            }
            catch (Exception exception) when (
                exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _unavailable = true;
                _reason = exception.Message;
                throw new NotSupportedException($"PaddleOCR 原生库不可用: {exception.Message}", exception);
            }

            var lines = new List<ScreenTextLine>();

            foreach (TextBlock block in result.TextBlocks)
            {
                if (string.IsNullOrWhiteSpace(block.Text) || block.BoxPoints.Count == 0)
                {
                    continue;
                }

                int left = block.BoxPoints.Min(point => point.X);
                int top = block.BoxPoints.Min(point => point.Y);
                int right = block.BoxPoints.Max(point => point.X);
                int bottom = block.BoxPoints.Max(point => point.Y);

                lines.Add(new ScreenTextLine(
                    ApplyJoiner(block.Text.Trim(), joiner, _language),
                    left,
                    top,
                    Math.Max(1, right - left),
                    Math.Max(1, bottom - top),
                    block.Score > 0 ? block.Score : null));
            }

            lines.Sort((a, b) => a.Top == b.Top
                ? a.Left.CompareTo(b.Left)
                : a.Top.CompareTo(b.Top));

            return lines;
        }
    }

    private void EnsureEngine(bool preferLatin, string? lang = null)
    {
        if (_unavailable)
        {
            return;
        }

        string target = ResolveTarget(preferLatin, lang);

        if (_engine is not null && string.Equals(_language, target, StringComparison.Ordinal))
        {
            return;
        }

        _engine?.Dispose();
        _engine = null;

        try
        {
            OCRModelConfig config = target == "V5_EN"
                ? OCRModelConfig.V5_EN
                : OCRModelConfig.V6_Small;
            var parameter = new OCRParameter
            {
                use_gpu = false,
                enable_mkldnn = true,
                cpu_math_library_num_threads = Math.Clamp(Environment.ProcessorCount, 2, 8),
                det = true,
                rec = true,
                cls = true,
                use_angle_cls = true,
                rec_batch_num = 6,
            };
            _engine = new PaddleOCREngine(config, parameter);
            _language = target;
            LogSink.Debug($"PaddleOCR 已初始化: {_language}");
        }
        catch (Exception exception)
        {
            _unavailable = true;
            _reason = exception.Message;
            LogSink.Warn($"PaddleOCR 初始化失败: {exception.Message}");
        }
    }

    private static string ResolveTarget(bool preferLatin, string? lang)
    {
        if (!string.IsNullOrWhiteSpace(lang))
        {
            return lang.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase)
                ? "V5_EN"
                : "V6_Small";
        }

        return preferLatin ? "V5_EN" : "V6_Small";
    }

    private static string ApplyJoiner(string text, string joiner, string language)
    {
        if (string.Equals(joiner, "none", StringComparison.OrdinalIgnoreCase))
        {
            return text.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        if (string.Equals(joiner, "auto", StringComparison.OrdinalIgnoreCase) &&
            language.StartsWith("V6", StringComparison.OrdinalIgnoreCase))
        {
            return text.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        return text;
    }

    private static bool IsAsciiOnly(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (ch > 127)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_sync)
        {
            _engine?.Dispose();
            _engine = null;
        }
    }
}
