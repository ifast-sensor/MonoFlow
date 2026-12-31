using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace MonoFlow.Infrastructure;

public sealed class PpOcrV5OnnxPageOcrService : ILocalPageOcrService, IDisposable
{
    public const string ModelName = "PP-OCRv5_mobile_det+PP-OCRv5_mobile_rec";


    private const string DetectorSha256 = "a431985659dc921974177a95adcfbb90fd9e51989a5e04d70d0b75f597b6e61d";
    private const string RecognizerSha256 = "da72dc72ca4dc220df0dfde68c1dedc31c58d3e76a25871122e5056227d50092";
    private const string RecognizerConfigSha256 = "5dfeb2777f6d0db8177d8128a8acfcf6e6276dc4ac73ea3bf0dc06d6a5e85d8e";
    private const int DetectorLongSide = 960;
    private const float DetectorPixelThreshold = 0.3f;
    private const float DetectorBoxThreshold = 0.6f;
    private const float DetectorUnclipRatio = 1.5f;
    private const int RecognizerHeight = 48;
    private const int RecognizerDefaultWidth = 320;
    private const int RecognizerMaximumWidth = 3200;

    private readonly string _directory;
    private readonly SemaphoreSlim _ocrGate = new(1, 1);
    private readonly int _threads;
    private readonly ILogger<PpOcrV5OnnxPageOcrService> _logger;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private OcrRuntime? _runtime;
    private string? _unavailableReason;
    private bool _initializationAttempted;

    public PpOcrV5OnnxPageOcrService(string directory, int threads = 1)
    {
        _directory = directory;
        if (threads is <1 or >4) throw new ArgumentOutOfRangeException(nameof(threads));
        _threads = threads;
        _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<PpOcrV5OnnxPageOcrService>.Instance;
    }

    public async Task<LocalPageOcrResult> RecognizeAsync(
        DocumentVisualImage image,
        CancellationToken cancellationToken = default)
    {
        var bytes = image.Bytes;
        if (bytes.Length == 0)
        {
            return Unavailable("页面图片不是可直接读取的内存图片");
        }

        var runtime = await GetRuntimeAsync(cancellationToken);
        if (runtime is null)
        {
            return Unavailable(_unavailableReason ?? "本地 OCR 模型未加载");
        }

        await _ocrGate.WaitAsync(cancellationToken);
        try
        {
            using var bitmap = SKBitmap.Decode(bytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0 || (long)bitmap.Width * bitmap.Height > 12000000)
            {
                return Failed("页面 JPEG 解码失败");
            }

            var boxes = DetectTextBoxes(runtime, bitmap, cancellationToken);
            var lines = new List<LocalOcrLine>(boxes.Count);
            foreach (var box in boxes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var crop = Crop(bitmap, box);
                var recognized = RecognizeLine(runtime, crop);
                if (!string.IsNullOrWhiteSpace(recognized.Text))
                {
                    lines.Add(new LocalOcrLine(recognized.Text, recognized.Confidence, box));
                }
            }

            var ordered = OrderLines(lines);
            return new LocalPageOcrResult(
                LocalPageOcrStatus.Succeeded,
                string.Join('\n', ordered.Select(line => line.Text)),
                ordered,
                ModelName,
                bitmap.Width,
                bitmap.Height);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local PP-OCRv5 page recognition failed: page={Page}", image.UnitNumber);
            return Failed($"本地 OCR 推理失败：{ex.Message}");
        }
        finally
        {
            _ocrGate.Release();
        }
    }

    private async Task<OcrRuntime?> GetRuntimeAsync(CancellationToken cancellationToken)
    {
        if (_runtime is not null || _initializationAttempted)
        {
            return _runtime;
        }

        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_runtime is not null || _initializationAttempted)
            {
                return _runtime;
            }

            _initializationAttempted = true;
            var modelDirectory = ResolveModelDirectory();
            var detectorPath = Path.Combine(modelDirectory, "det.onnx");
            var recognizerPath = Path.Combine(modelDirectory, "rec.onnx");
            var recognizerConfigPath = Path.Combine(modelDirectory, "rec.yml");
            var required = new[] { detectorPath, recognizerPath, recognizerConfigPath };
            var missing = required.Where(path => !File.Exists(path)).Select(Path.GetFileName).ToArray();
            if (missing.Length > 0)
            {
                _unavailableReason = $"本地 OCR 模型未安装：{string.Join("、", missing)}";
                _logger.LogWarning(
                    "Local PP-OCRv5 disabled because model files are missing: directory={Directory}, files={Files}",
                    modelDirectory,
                    string.Join(',', missing));
                return null;
            }

            VerifySha256(detectorPath, DetectorSha256);
            VerifySha256(recognizerPath, RecognizerSha256);
            VerifySha256(recognizerConfigPath, RecognizerConfigSha256);
            var characters = ReadCharacterDictionary(recognizerConfigPath);

            NativeInferenceRuntime.EnsureInitialized();
            using var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING,
                IntraOpNumThreads = _threads,
                InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
            };
            var detector = new InferenceSession(detectorPath, sessionOptions);
            try
            {
                var recognizer = new InferenceSession(recognizerPath, sessionOptions);
                _runtime = new OcrRuntime(detector, recognizer, characters);
            }
            catch
            {
                detector.Dispose();
                throw;
            }

            _logger.LogInformation(
                "Local PP-OCRv5 loaded: directory={Directory}, dictionaryCharacters={Characters}",
                modelDirectory,
                characters.Count);
            return _runtime;
        }
        catch (Exception ex)
        {
            _unavailableReason = $"本地 OCR 模型加载失败：{ex.Message}";
            _logger.LogError(ex, "Local PP-OCRv5 initialization failed");
            return null;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private string ResolveModelDirectory() => _directory;

    private static IReadOnlyList<LocalOcrBox> DetectTextBoxes(
        OcrRuntime runtime,
        SKBitmap source,
        CancellationToken cancellationToken)
    {
        var (inputBitmap, inputWidth, inputHeight) = ResizeForDetection(source);
        using (inputBitmap)
        {
            var tensor = CreateDetectionTensor(inputBitmap);
            var input = NamedOnnxValue.CreateFromTensor(runtime.DetectorInputName, tensor);
            using var results = runtime.Detector.Run([input]);
            var output = results.First().AsTensor<float>();
            var dimensions = output.Dimensions.ToArray();
            if (dimensions.Length < 2)
            {
                throw new InvalidOperationException("PP-OCRv5 检测模型输出维度无效");
            }

            var mapHeight = dimensions[^2];
            var mapWidth = dimensions[^1];
            var map = output.ToArray();
            var components = FindComponents(map, mapWidth, mapHeight, cancellationToken);
            var scaleX = (double)source.Width / inputWidth;
            var scaleY = (double)source.Height / inputHeight;
            return components
                .Where(component => component.Score >= DetectorBoxThreshold)
                .Select(component => ExpandAndScale(component, scaleX, scaleY, source.Width, source.Height))
                .Where(box => box.Width >= 3 && box.Height >= 3)
                .Take(1000)
                .ToArray();
        }
    }

    private static (string Text, double Confidence) RecognizeLine(OcrRuntime runtime, SKBitmap source)
    {
        var tensor = CreateRecognitionTensor(source);
        var input = NamedOnnxValue.CreateFromTensor(runtime.RecognizerInputName, tensor);
        using var results = runtime.Recognizer.Run([input]);
        var output = results.First().AsTensor<float>();
        var dimensions = output.Dimensions.ToArray();
        if (dimensions.Length != 3 || dimensions[0] != 1)
        {
            throw new InvalidOperationException("PP-OCRv5 识别模型输出维度无效");
        }

        var timeSteps = dimensions[1];
        var classCount = dimensions[2];
        if (classCount != runtime.Characters.Count + 2)
        {
            throw new InvalidOperationException(
                $"PP-OCRv5 字典与模型不匹配：classes={classCount}, dictionary={runtime.Characters.Count}");
        }

        var values = output.ToArray();
        var text = new System.Text.StringBuilder();
        var confidences = new List<double>();
        var previousIndex = -1;
        for (var step = 0; step < timeSteps; step++)
        {
            var offset = step * classCount;
            var bestIndex = 0;
            var bestValue = values[offset];
            for (var classIndex = 1; classIndex < classCount; classIndex++)
            {
                var value = values[offset + classIndex];
                if (value > bestValue)
                {
                    bestValue = value;
                    bestIndex = classIndex;
                }
            }

            if (bestIndex != 0 && bestIndex != previousIndex)
            {
                var characterIndex = bestIndex - 1;
                text.Append(characterIndex == runtime.Characters.Count
                    ? " "
                    : runtime.Characters[characterIndex]);
                confidences.Add(ToProbability(values, offset, classCount, bestValue));
            }
            previousIndex = bestIndex;
        }

        return (text.ToString(), confidences.Count == 0 ? 0 : confidences.Average());
    }

    private static DenseTensor<float> CreateDetectionTensor(SKBitmap bitmap)
    {
        var height = bitmap.Height;
        var width = bitmap.Width;
        var tensor = new DenseTensor<float>(new[] { 1, 3, height, width });
        var pixels = bitmap.Pixels;
        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var color = pixels[row + x];
                tensor[0, 0, y, x] = ((color.Blue / 255f) - 0.485f) / 0.229f;
                tensor[0, 1, y, x] = ((color.Green / 255f) - 0.456f) / 0.224f;
                tensor[0, 2, y, x] = ((color.Red / 255f) - 0.406f) / 0.225f;
            }
        }
        return tensor;
    }

    private static DenseTensor<float> CreateRecognitionTensor(SKBitmap source)
    {
        var ratio = (double)source.Width / Math.Max(1, source.Height);
        var targetWidth = Math.Clamp(
            Math.Max(RecognizerDefaultWidth, (int)Math.Ceiling(RecognizerHeight * ratio)),
            RecognizerDefaultWidth,
            RecognizerMaximumWidth);
        var resizedWidth = Math.Min(targetWidth, Math.Max(1, (int)Math.Ceiling(RecognizerHeight * ratio)));
        using var resized = source.Resize(
            new SKImageInfo(resizedWidth, RecognizerHeight, SKColorType.Bgra8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
            ?? throw new InvalidOperationException("OCR 文本行缩放失败");
        var tensor = new DenseTensor<float>(new[] { 1, 3, RecognizerHeight, targetWidth });
        var pixels = resized.Pixels;
        for (var y = 0; y < RecognizerHeight; y++)
        {
            var row = y * resizedWidth;
            for (var x = 0; x < resizedWidth; x++)
            {
                var color = pixels[row + x];
                tensor[0, 0, y, x] = (color.Blue / 255f - 0.5f) / 0.5f;
                tensor[0, 1, y, x] = (color.Green / 255f - 0.5f) / 0.5f;
                tensor[0, 2, y, x] = (color.Red / 255f - 0.5f) / 0.5f;
            }
        }
        return tensor;
    }

    private static (SKBitmap Bitmap, int Width, int Height) ResizeForDetection(SKBitmap source)
    {
        var scale = Math.Min(1d, (double)DetectorLongSide / Math.Max(source.Width, source.Height));
        var width = Math.Max(32, (int)Math.Round(source.Width * scale / 32d) * 32);
        var height = Math.Max(32, (int)Math.Round(source.Height * scale / 32d) * 32);
        var resized = source.Resize(
            new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
            ?? throw new InvalidOperationException("OCR 页面缩放失败");
        return (resized, width, height);
    }

    private static IReadOnlyList<DetectionComponent> FindComponents(
        IReadOnlyList<float> map,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var visited = new bool[width * height];
        var queue = new Queue<int>();
        var components = new List<DetectionComponent>();
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var start = y * width + x;
                if (visited[start] || map[start] < DetectorPixelThreshold)
                {
                    continue;
                }

                visited[start] = true;
                queue.Enqueue(start);
                var left = x;
                var right = x;
                var top = y;
                var bottom = y;
                var pixels = 0;
                double score = 0;
                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();
                    var currentY = current / width;
                    var currentX = current - currentY * width;
                    left = Math.Min(left, currentX);
                    right = Math.Max(right, currentX);
                    top = Math.Min(top, currentY);
                    bottom = Math.Max(bottom, currentY);
                    pixels++;
                    score += map[current];

                    for (var offsetY = -1; offsetY <= 1; offsetY++)
                    {
                        for (var offsetX = -1; offsetX <= 1; offsetX++)
                        {
                            if (offsetX == 0 && offsetY == 0) continue;
                            var nextX = currentX + offsetX;
                            var nextY = currentY + offsetY;
                            if (nextX < 0 || nextY < 0 || nextX >= width || nextY >= height) continue;
                            var next = nextY * width + nextX;
                            if (visited[next] || map[next] < DetectorPixelThreshold) continue;
                            visited[next] = true;
                            queue.Enqueue(next);
                        }
                    }
                }

                if (pixels >= 8 && right - left >= 2 && bottom - top >= 2)
                {
                    components.Add(new DetectionComponent(left, top, right + 1, bottom + 1, score / pixels));
                }
            }
        }
        return components;
    }

    private static LocalOcrBox ExpandAndScale(
        DetectionComponent component,
        double scaleX,
        double scaleY,
        int sourceWidth,
        int sourceHeight)
    {
        var width = component.Right - component.Left;
        var height = component.Bottom - component.Top;
        var area = width * height;
        var perimeter = Math.Max(1, 2 * (width + height));
        var expansion = area * DetectorUnclipRatio / perimeter;
        return new LocalOcrBox(
            Math.Clamp((int)Math.Floor((component.Left - expansion) * scaleX), 0, sourceWidth - 1),
            Math.Clamp((int)Math.Floor((component.Top - expansion) * scaleY), 0, sourceHeight - 1),
            Math.Clamp((int)Math.Ceiling((component.Right + expansion) * scaleX), 1, sourceWidth),
            Math.Clamp((int)Math.Ceiling((component.Bottom + expansion) * scaleY), 1, sourceHeight));
    }

    private static SKBitmap Crop(SKBitmap source, LocalOcrBox box)
    {
        var width = Math.Max(1, box.Width);
        var height = Math.Max(1, box.Height);
        var result = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(
            source,
            new SKRect(box.Left, box.Top, box.Right, box.Bottom),
            new SKRect(0, 0, width, height));
        return result;
    }

    private static IReadOnlyList<LocalOcrLine> OrderLines(IReadOnlyList<LocalOcrLine> lines)
    {
        var ordered = lines.OrderBy(line => line.Box.Top).ThenBy(line => line.Box.Left).ToList();
        for (var index = 0; index < ordered.Count - 1; index++)
        {
            for (var next = index + 1; next < ordered.Count; next++)
            {
                var tolerance = Math.Min(ordered[index].Box.Height, ordered[next].Box.Height) / 2;
                if (Math.Abs(ordered[index].Box.Top - ordered[next].Box.Top) > tolerance) break;
                if (ordered[next].Box.Left < ordered[index].Box.Left)
                {
                    (ordered[index], ordered[next]) = (ordered[next], ordered[index]);
                }
            }
        }
        return ordered;
    }

    private static double ToProbability(IReadOnlyList<float> values, int offset, int count, float bestValue)
    {
        if (bestValue is >= 0 and <= 1.0001f)
        {
            return bestValue;
        }

        double sum = 0;
        for (var index = 0; index < count; index++)
        {
            sum += Math.Exp(values[offset + index] - bestValue);
        }
        return sum <= 0 ? 0 : 1d / sum;
    }

    private static IReadOnlyList<string> ReadCharacterDictionary(string path)
    {
        var characters = new List<string>();
        var reading = false;
        foreach (var line in File.ReadLines(path))
        {
            if (!reading)
            {
                reading = line.Trim() == "character_dict:";
                continue;
            }

            if (!line.StartsWith("  - ", StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(line)) break;
                continue;
            }

            var value = line[4..];
            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            {
                value = value[1..^1].Replace("''", "'", StringComparison.Ordinal);
            }
            else if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = System.Text.Json.JsonSerializer.Deserialize<string>(value) ?? string.Empty;
            }
            characters.Add(value);
        }

        if (characters.Count < 1000)
        {
            throw new InvalidDataException($"PP-OCRv5 字符字典不完整：{characters.Count}");
        }
        return characters;
    }

    private static void VerifySha256(string path, string expected)
    {
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"模型文件校验失败：{Path.GetFileName(path)}");
        }
    }

    private static LocalPageOcrResult Unavailable(string reason) =>
        new(LocalPageOcrStatus.Unavailable, string.Empty, [], ModelName, 0, 0, reason);

    private static LocalPageOcrResult Failed(string reason) =>
        new(LocalPageOcrStatus.Failed, string.Empty, [], ModelName, 0, 0, reason);

    public void Dispose()
    {
        _runtime?.Dispose();
        _ocrGate.Dispose();
        _initializationLock.Dispose();
    }

    private sealed class OcrRuntime(
        InferenceSession detector,
        InferenceSession recognizer,
        IReadOnlyList<string> characters) : IDisposable
    {
        public InferenceSession Detector { get; } = detector;
        public InferenceSession Recognizer { get; } = recognizer;
        public IReadOnlyList<string> Characters { get; } = characters;
        public string DetectorInputName { get; } = detector.InputMetadata.Keys.Single();
        public string RecognizerInputName { get; } = recognizer.InputMetadata.Keys.Single();

        public void Dispose()
        {
            Detector.Dispose();
            Recognizer.Dispose();
        }
    }

    private sealed record DetectionComponent(int Left, int Top, int Right, int Bottom, double Score);
}
