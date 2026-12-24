using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.IO;
using System.Linq;

namespace Baballonia.Services;

public class DefaultInferenceRunner(ILoggerFactory loggerFactory) : IInferenceRunner, IDisposable
{
    public Size InputSize { get; private set; }
    public int OutputSize { get; private set; }
    public DenseTensor<float> InputTensor { get; private set; }
    private ILogger _logger;
    private InferenceSession _session;
    private RunOptions _runOptions;
    private string[] _inputNames;
    private string[] _outputNames;
    private OrtValue[] _inputs = [];
    private OrtValue[] _outputs = [];

    /// <summary>
    /// Loads/reloads the ONNX model and setups the environment
    /// </summary>
    public void Setup(string modelPath, bool useGpu = true)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"{modelPath} does not exist");

        _logger = loggerFactory.CreateLogger(this.GetType().Name + "." + Path.GetFileName(modelPath));

        using var sessionOptions = SetupSessionOptions();
        if (useGpu)
            ConfigurePlatformSpecificGpu(sessionOptions, modelPath);
        else
            sessionOptions.AppendExecutionProvider_CPU();

        // Bind the same tensor memory for every frame. A runner belongs to one pipeline worker.
        var session = new InferenceSession(modelPath, sessionOptions);
        OrtValue? input = null;
        OrtValue? output = null;
        RunOptions? runOptions = null;
        try
        {
            var inputInfo = session.InputMetadata.First();
            var outputInfo = session.OutputMetadata.First();
            var dimensions = inputInfo.Value.Dimensions;
            var tensor = new DenseTensor<float>([1, dimensions[1], dimensions[2], dimensions[3]]);
            input = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance,
                tensor.Buffer, [1, dimensions[1], dimensions[2], dimensions[3]]);
            // Both bundled models have a symbolic batch dimension and a fixed number of values.
            // Request a runtime-sized output below for models with a dynamic expression count.
            var shape = outputInfo.Value.Dimensions;
            if (shape.Length == 2 && shape[0] is -1 or 1 && shape[1] > 0)
                output = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance,
                    TensorElementType.Float, [1, shape[1]]);
            runOptions = new RunOptions();

            Dispose();
            _session = session;
            _runOptions = runOptions;
            _inputNames = [inputInfo.Key];
            _outputNames = [outputInfo.Key];
            _inputs = [input];
            _outputs = output == null ? [] : [output];
            InputTensor = tensor;
            InputSize = new Size(dimensions[3], dimensions[2]);
            OutputSize = 0;
        }
        catch
        {
            runOptions?.Dispose();
            output?.Dispose();
            input?.Dispose();
            session.Dispose();
            throw;
        }

        _logger.LogInformation("{} initialization finished", modelPath);
    }

    /// <summary>
    /// Per-platform hardware accel. detection/activation
    /// </summary>
    /// <param name="sessionOptions"></param>
    /// <param name="modelName"></param>
    private void ConfigurePlatformSpecificGpu(SessionOptions sessionOptions, string modelName)
    {
        // "The Android Neural Networks API (NNAPI) is an Android C API designed for
        // running computationally intensive operations for machine learning on Android devices."
        // It was added in Android 8.1 and will be deprecated in Android 15
        if (OperatingSystem.IsAndroid() &&
            OperatingSystem.IsAndroidVersionAtLeast(8, 1) && // At least 8.1
            !OperatingSystem.IsAndroidVersionAtLeast(15)) // At most 15
        {
            sessionOptions.AppendExecutionProvider_Nnapi();
            _logger.LogInformation("Initialized ExecutionProvider: nnAPI for {ModelName}", modelName);
            return;
        }

        if (OperatingSystem.IsIOS() ||
            OperatingSystem.IsMacCatalyst() ||
            OperatingSystem.IsMacOS() ||
            OperatingSystem.IsWatchOS() ||
            OperatingSystem.IsTvOS())
        {
            sessionOptions.AppendExecutionProvider_CoreML();
            _logger.LogInformation("Initialized ExecutionProvider: CoreML for {ModelName}", modelName);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // If DirectML is supported on the user's system, try using it first.
            // This has support for both AMD and Nvidia GPUs, and uses less memory in my testing
            try
            {
                sessionOptions.AppendExecutionProvider_DML();
                _logger.LogInformation("Initialized ExecutionProvider: DirectML for {ModelName}", modelName);
                return;
            }
            catch (Exception)
            {
                _logger.LogWarning("Failed to create DML Execution Provider on Windows. Falling back to CUDA...");
            }
        }

        // If the user's system does not support DirectML (for whatever reason,
        // it's shipped with Windows 10, version 1903(10.0; Build 18362)+
        // Fallback on good ol' CUDA
        try
        {
            sessionOptions.AppendExecutionProvider_CUDA();
            _logger.LogInformation("Initialized ExecutionProvider: CUDA for {ModelName}", modelName);
            return;
        }
        catch (Exception)
        {
            _logger.LogWarning("Failed to create CUDA Execution Provider.");
        }

        // And, if CUDA fails (or we have an AMD card)
        // Try one more time with MiGraphX
        try
        {
            sessionOptions.AppendExecutionProvider_MIGraphX();
            _logger.LogInformation("Initialized ExecutionProvider: MIGraphX for {ModelName}", modelName);
            return;
        }
        catch (Exception)
        {
            _logger.LogWarning("Failed to create MIGraphX Execution Provider.");
        }

        // Finally, try OpenVINO (for Intel CPUs/GPUs)
        try
        {
            sessionOptions.AppendExecutionProvider_OpenVINO();
            _logger.LogInformation("Initialized ExecutionProvider: OpenVINO for {ModelName}", modelName);
            return;
        }
        catch (Exception)
        {
            _logger.LogWarning("Failed to create OpenVINO Execution Provider.");
        }

        _logger.LogWarning("No GPU acceleration will be applied.");
        sessionOptions.AppendExecutionProvider_CPU();
    }

    /// <summary>
    /// Make our SessionOptions *fancy*
    /// </summary>
    /// <returns></returns>
    private SessionOptions SetupSessionOptions()
    {
        // Random environment variable(s) to speed up webcam opening on the MSMF backend.
        // https://github.com/opencv/opencv/issues/17687
        Environment.SetEnvironmentVariable("OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS", "0");
        Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "1");

        // Setup inference backend
        var sessionOptions = new SessionOptions();
        sessionOptions.InterOpNumThreads = 1;
        sessionOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        if (Utils.IsSupportedDesktopOS)
        {
            // Two models can run concurrently. Avoid creating one full CPU pool per camera,
            // but keep helpers ready between operators within a single inference pass.
            sessionOptions.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            sessionOptions.AddSessionConfigEntry("session.force_spinning_stop", "1");
        }
        else
        {
            sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        }
        sessionOptions.EnableMemoryPattern = true;
        return sessionOptions;
    }

    /// <summary>
    /// Runs inference on current InputTensor
    /// </summary>
    /// <returns></returns>
    public float[] Run()
    {
        // Consumers can retain an expression array after the next inference has started.
        float[] output;
        if (_outputs.Length != 0)
        {
            _session.Run(_runOptions, _inputNames, _inputs, _outputNames, _outputs);
            output = _outputs[0].GetTensorDataAsSpan<float>().ToArray();
        }
        else
        {
            using var results = _session.Run(_runOptions, _inputNames, _inputs, _outputNames);
            output = results[0].GetTensorDataAsSpan<float>().ToArray();
        }
        OutputSize = output.Length;
        return output;
    }

    public void Dispose()
    {
        foreach (var value in _outputs) value.Dispose();
        foreach (var value in _inputs) value.Dispose();
        _outputs = [];
        _inputs = [];
        _runOptions?.Dispose();
        _session?.Dispose();
    }

    public DenseTensor<float> GetInputTensor()
    {
        return InputTensor;
    }
}
