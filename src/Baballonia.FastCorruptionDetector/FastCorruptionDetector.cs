using OpenCvSharp;

namespace Baballonia.FastCorruptionDetector;

public class CorruptionResult
{
    public bool LeftCorrupted { get; set; }
    public bool RightCorrupted { get; set; }
    public double LeftValue { get; set; }
    public double RightValue { get; set; }
    public double LeftThreshold { get; set; }
    public double RightThreshold { get; set; }
}

public class DetectionStats
{
    public int TotalFrames { get; set; }
    public int CorruptedLeft { get; set; }
    public int CorruptedRight { get; set; }
    public double CorruptionRateLeft { get; set; }
    public double CorruptionRateRight { get; set; }
    public double BaseThreshold { get; set; }
    public double CurrentThreshold { get; set; }
    public int ThresholdUpdates { get; set; }
    public bool AdaptiveEnabled { get; set; }
}

public class FastCorruptionDetector(
    double threshold = 0.022669,
    bool useAdaptive = true,
    int adaptationWindow = 100) : IDisposable
{
    private readonly double _baseThreshold = threshold;
    private double _currentThreshold = threshold;

    private readonly Queue<double> _recentValues = new();
    private readonly Mat _gray = new();
    private readonly Mat _normalized = new();
    private readonly Mat _rowMeans = new();
    private double[] _sortBuffer = [];

    private int _totalFrames;
    private int _detectedCorruptedLeft;
    private int _detectedCorruptedRight;
    private int _thresholdUpdates;

    private double CalculateRowPatternConsistency(Mat image)
    {
        if (image.Rows <= 1 || image.Cols == 0)
            return 0.0;

        var gray = image;
        switch (image.Channels())
        {
            case 1:
                break;
            case 3:
                Cv2.CvtColor(image, _gray, ColorConversionCodes.BGR2GRAY);
                gray = _gray;
                break;
            default:
                // The original Cv2.Mean(row).Val0 used the first channel for other layouts.
                Cv2.ExtractChannel(image, _gray, 0);
                gray = _gray;
                break;
        }

        // Keep the original float normalization and double accumulation, but reduce all
        // rows in one OpenCV call. OpenCV reuses both output buffers at a fixed resolution.
        gray.ConvertTo(_normalized, MatType.CV_32F, 1.0 / 255.0);
        Cv2.Reduce(_normalized, _rowMeans, ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_64F);
        var means = _rowMeans.AsSpan<double>();

        double sum = 0;
        for (int i = 1; i < means.Length; i++)
            sum += means[i] - means[i - 1];

        double mean = sum / (means.Length - 1);
        double squaredError = 0;
        for (int i = 1; i < means.Length; i++)
        {
            var centered = means[i] - means[i - 1] - mean;
            squaredError += centered * centered;
        }
        return Math.Sqrt(squaredError / (means.Length - 1));
    }

    private void UpdateAdaptiveThreshold(double value)
    {
        if (!useAdaptive)
            return;

        _recentValues.Enqueue(value);

        if (_recentValues.Count > adaptationWindow)
        {
            _recentValues.Dequeue();
        }

        if (_recentValues.Count < 20)
            return;

        if (_sortBuffer.Length < _recentValues.Count)
            _sortBuffer = new double[Math.Min(adaptationWindow, Math.Max(128, _recentValues.Count * 2))];
        _recentValues.CopyTo(_sortBuffer, 0);
        var values = _sortBuffer.AsSpan(0, _recentValues.Count);
        values.Sort();

        double median = values[values.Length / 2];

        for (int i = 0; i < values.Length; i++)
            values[i] = Math.Abs(values[i] - median);
        values.Sort();
        double mad = values[values.Length / 2];

        double adaptiveThreshold = median + 3.0 * mad;

        double minThreshold = _baseThreshold * 0.5;
        double maxThreshold = _baseThreshold * 3.0;

        _currentThreshold = Math.Max(minThreshold, Math.Min(maxThreshold, adaptiveThreshold));
        _thresholdUpdates++;
    }

    public (bool isCorrupted, double metricValue, double thresholdUsed) IsCorrupted(Mat frame)
    {
        // Decoded capture files share one detector across frames.
        lock (_recentValues)
        {
            double metricValue = CalculateRowPatternConsistency(frame);
            UpdateAdaptiveThreshold(metricValue);
            return (metricValue > _currentThreshold, metricValue, _currentThreshold);
        }
    }

    public void Dispose()
    {
        lock (_recentValues)
        {
            _gray.Dispose();
            _normalized.Dispose();
            _rowMeans.Dispose();
        }
    }

    public CorruptionResult ProcessFramePair(Mat leftFrame, Mat rightFrame)
    {
        _totalFrames++;

        var (leftCorrupted, leftValue, leftThreshold) = IsCorrupted(leftFrame);
        var (rightCorrupted, rightValue, rightThreshold) = IsCorrupted(rightFrame);

        if (leftCorrupted)
            _detectedCorruptedLeft++;
        if (rightCorrupted)
            _detectedCorruptedRight++;

        return new CorruptionResult
        {
            LeftCorrupted = leftCorrupted,
            RightCorrupted = rightCorrupted,
            LeftValue = leftValue,
            RightValue = rightValue,
            LeftThreshold = leftThreshold,
            RightThreshold = rightThreshold
        };
    }

    public DetectionStats GetStats()
    {
        return new DetectionStats
        {
            TotalFrames = _totalFrames,
            CorruptedLeft = _detectedCorruptedLeft,
            CorruptedRight = _detectedCorruptedRight,
            CorruptionRateLeft = _detectedCorruptedLeft / (double)Math.Max(1, _totalFrames),
            CorruptionRateRight = _detectedCorruptedRight / (double)Math.Max(1, _totalFrames),
            BaseThreshold = _baseThreshold,
            CurrentThreshold = _currentThreshold,
            ThresholdUpdates = _thresholdUpdates,
            AdaptiveEnabled = useAdaptive
        };
    }
}
