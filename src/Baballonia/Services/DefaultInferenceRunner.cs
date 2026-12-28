using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Baballonia.Services;

public class DefaultInferenceRunner(ILoggerFactory loggerFactory) : IInferenceRunner, IDisposable
{
    public Size InputSize { get; private set; }
    public string ExecutionProvider { get; private set; } = "Uninitialized";
    public int OutputSize { get; private set; }
    public DenseTensor<float> InputTensor { get; private set; }
    private ILogger _logger;
    private InferenceSession? _session;
    private RunOptions? _runOptions;
    private OrtIoBinding? _ioBinding;
    private string[] _inputNames = [];
    private string[] _outputNames = [];
    private OrtValue[] _inputs = [];
    private OrtValue[] _outputs = [];
    private int[]? _eyeOutputIndices;

    /// <summary>
    /// Loads/reloads the ONNX model and setups the environment
    /// </summary>
    public void Setup(string modelPath, bool useGpu = true, bool isEyeModel = false)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"{modelPath} does not exist");

        _logger = loggerFactory.CreateLogger(this.GetType().Name + "." + Path.GetFileName(modelPath));

        try
        {
            LoadModel(modelPath, useGpu, isEyeModel);
        }
        catch (OnnxRuntimeException ex) when (useGpu)
        {
            // A driver can accept registration but fail during graph compilation or the first run.
            _logger.LogWarning(ex, "Could not initialize accelerated inference for {ModelPath}. Retrying on CPU", modelPath);
            LoadModel(modelPath, false, isEyeModel);
        }
    }

    private void LoadModel(string modelPath, bool useGpu, bool isEyeModel)
    {
        using var sessionOptions = SetupSessionOptions(isEyeModel);
        var provider = "CPU";
        if (useGpu)
            provider = ConfigurePlatformSpecificGpu(sessionOptions);
        else
            sessionOptions.AppendExecutionProvider_CPU();

        if (provider == "CPU")
        {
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

            if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && isEyeModel)
            {
                // The small two-tower eye CNN runs faster on x64 without NCHWc layout
                // conversions.
                sessionOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED;
            }
        }
        else
        {
            // Let the CPU sleep during GPU work. Spinning here can consume a whole
            // core per stream even though the model is running on the GPU.
            sessionOptions.IntraOpNumThreads = 1;
            sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            sessionOptions.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        }

        // Bind the same tensor memory for every frame. A runner belongs to one pipeline worker.
        var session = new InferenceSession(modelPath, sessionOptions);
        OrtValue? input = null;
        OrtValue? output = null;
        RunOptions? runOptions = null;
        OrtIoBinding? ioBinding = null;
        try
        {
            var inputInfo = session.InputMetadata.First();
            var outputInfo = session.OutputMetadata.First();
            var dimensions = inputInfo.Value.Dimensions;
            // The eye pipeline supplies four pairs of grayscale frames. A face
            // model can warm up successfully but cannot consume that history.
            if (isEyeModel && dimensions is not [1 or -1, 8, > 0, > 0])
                throw new InvalidDataException("The eye model must accept eight image channels.");
            var tensor = new DenseTensor<float>([1, dimensions[1], dimensions[2], dimensions[3]]);
            input = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance,
                tensor.Buffer, [1, dimensions[1], dimensions[2], dimensions[3]]);
            // Request a runtime-sized output for models with a dynamic expression count.
            var shape = outputInfo.Value.Dimensions;
            if (shape.Length == 2 && shape[0] is -1 or 1 && shape[1] > 0)
                output = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance,
                    TensorElementType.Float, [1, shape[1]]);
            runOptions = new RunOptions();
            string[] inputNames = [inputInfo.Key];
            string[] outputNames = [outputInfo.Key];
            OrtValue[] inputs = [input];
            OrtValue[] outputs = output == null ? [] : [output];

            if (output != null && provider == "CPU")
            {
                ioBinding = session.CreateIoBinding();
                ioBinding.BindInput(inputInfo.Key, input);
                ioBinding.BindOutput(outputInfo.Key, output);
            }

            // Pay first-run kernel and buffer setup costs on the model loader thread.
            // A failed warm-up must leave the current session usable during a reload.
            int[]? eyeOutputIndices = null;
            if (ioBinding != null)
            {
                session.RunWithBinding(runOptions, ioBinding);
                if (isEyeModel) eyeOutputIndices = ValidateEyeOutput(session, output!);
            }
            else if (output != null)
            {
                session.Run(runOptions, inputNames, inputs, outputNames, outputs);
                if (isEyeModel) eyeOutputIndices = ValidateEyeOutput(session, output);
            }
            else
            {
                using var results = session.Run(runOptions, inputNames, inputs, outputNames);
                if (isEyeModel) eyeOutputIndices = ValidateEyeOutput(session, results[0]);
            }

            Dispose();
            _session = session;
            _runOptions = runOptions;
            _ioBinding = ioBinding;
            _inputNames = inputNames;
            _outputNames = outputNames;
            _inputs = inputs;
            _outputs = outputs;
            _eyeOutputIndices = eyeOutputIndices;
            InputTensor = tensor;
            InputSize = new Size(dimensions[3], dimensions[2]);
            OutputSize = 0;
            ExecutionProvider = provider;
        }
        catch
        {
            ioBinding?.Dispose();
            runOptions?.Dispose();
            output?.Dispose();
            input?.Dispose();
            session.Dispose();
            throw;
        }

        _logger.LogInformation("Initialized {ModelPath} with {Provider}", modelPath, provider);
    }

    private static readonly string[] RequiredEyeBlendshapes =
    [
        "rightEyeY", "rightEyeX", "rightEyeLid",
        "leftEyeY", "leftEyeX", "leftEyeLid"
    ];

    private static int[]? ValidateEyeOutput(InferenceSession session, OrtValue output)
    {
        var values = output.GetTensorDataAsSpan<float>();
        if (values.Length == Utils.EyeRawExpressions) return null;

        // BabbleTrainer 1.5.2+ exports 12 (or 15 with consensus heads) named eye channels.
        // Resolve the 6 stable gaze and lid channels by name from blendshape_names metadata.
        if (values.Length > Utils.EyeRawExpressions &&
            session.ModelMetadata.CustomMetadataMap.TryGetValue("blendshape_names", out var namesJson) &&
            JsonSerializer.Deserialize<string[]>(namesJson) is { } names &&
            names.Length == values.Length)
        {
            var indices = new int[RequiredEyeBlendshapes.Length];
            for (int i = 0; i < RequiredEyeBlendshapes.Length; i++)
            {
                var idx = Array.IndexOf(names, RequiredEyeBlendshapes[i]);
                if (idx < 0)
                    throw new InvalidDataException("Unrecognized eye model output layout.");
                indices[i] = idx;
            }
            return indices;
        }
        throw new InvalidDataException("Unrecognized eye model output layout.");
    }

    private float[] ReadOutput(OrtValue output)
    {
        var values = output.GetTensorDataAsSpan<float>();
        if (_eyeOutputIndices is { } indices)
        {
            var result = new float[indices.Length];
            for (int i = 0; i < indices.Length; i++)
                result[i] = values[indices[i]];
            return result;
        }
        return values.ToArray();
    }

    /// <summary>
    /// Per-platform hardware accel. detection/activation
    /// </summary>
    private string ConfigurePlatformSpecificGpu(SessionOptions sessionOptions)
    {
        // "The Android Neural Networks API (NNAPI) is an Android C API designed for
        // running computationally intensive operations for machine learning on Android devices."
        // It was added in Android 8.1 and will be deprecated in Android 15
        if (OperatingSystem.IsAndroid() &&
            OperatingSystem.IsAndroidVersionAtLeast(8, 1) && // At least 8.1
            !OperatingSystem.IsAndroidVersionAtLeast(15)) // At most 15
        {
            sessionOptions.AppendExecutionProvider_Nnapi();
            return "nnAPI";
        }

        if (OperatingSystem.IsIOS() ||
            OperatingSystem.IsMacCatalyst() ||
            OperatingSystem.IsMacOS() ||
            OperatingSystem.IsWatchOS() ||
            OperatingSystem.IsTvOS())
        {
            try
            {
                sessionOptions.AppendExecutionProvider("CoreML", new Dictionary<string, string>
                {
                    ["ModelFormat"] = "MLProgram",
                    ["MLComputeUnits"] = "ALL"
                });
            }
            catch (Exception)
            {
                sessionOptions.AppendExecutionProvider_CoreML();
            }
            return "CoreML";
        }

        if (OperatingSystem.IsWindows())
        {
            sessionOptions.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            sessionOptions.EnableMemoryPattern = false;
            // If DirectML is supported on the user's system, try using it first.
            // This has support for both AMD and Nvidia GPUs, and uses less memory in my testing
            try
            {
                sessionOptions.AppendExecutionProvider_DML();
                return "DirectML";
            }
            catch (Exception)
            {
                sessionOptions.EnableMemoryPattern = true;
                _logger.LogWarning("Failed to create DML Execution Provider on Windows. Falling back to CUDA...");
            }
        }

        var availableProviders = OrtEnv.Instance().GetAvailableProviders();

        // If the user's system does not support DirectML (for whatever reason,
        // it's shipped with Windows 10, version 1903(10.0; Build 18362)+
        // Fallback on good ol' CUDA
        if (availableProviders.Contains("CUDAExecutionProvider"))
        {
            try
            {
                sessionOptions.AppendExecutionProvider_CUDA();
                return "CUDA";
            }
            catch (Exception)
            {
                _logger.LogWarning("Failed to create CUDA Execution Provider.");
            }
        }

        // And, if CUDA fails (or we have an AMD card)
        // Try one more time with MiGraphX
        if (availableProviders.Contains("MIGraphXExecutionProvider"))
        {
            try
            {
                sessionOptions.AppendExecutionProvider_MIGraphX();
                return "MIGraphX";
            }
            catch (Exception)
            {
                _logger.LogWarning("Failed to create MIGraphX Execution Provider.");
            }
        }

        // Finally, try OpenVINO (for Intel CPUs/GPUs)
        if (availableProviders.Contains("OpenVINOExecutionProvider"))
        {
            try
            {
                sessionOptions.AppendExecutionProvider_OpenVINO();
                return "OpenVINO";
            }
            catch (Exception)
            {
                _logger.LogWarning("Failed to create OpenVINO Execution Provider.");
            }
        }

        _logger.LogWarning("No GPU acceleration will be applied.");
        sessionOptions.AppendExecutionProvider_CPU();
        return "CPU";
    }

    private static SessionOptions SetupSessionOptions(bool isEyeModel)
    {
        // Setup inference backend
        var sessionOptions = new SessionOptions();
        // The eye export names its symbolic batch dimension "batch_size". The four
        // temporal samples are channels of a single input, never separate batch items.
        if (isEyeModel)
            sessionOptions.AddFreeDimensionOverrideByName("batch_size", 1);
        sessionOptions.InterOpNumThreads = 1;
        sessionOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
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
        if (_ioBinding != null)
        {
            _session!.RunWithBinding(_runOptions!, _ioBinding);
            output = ReadOutput(_outputs[0]);
        }
        else if (_outputs.Length != 0)
        {
            _session!.Run(_runOptions!, _inputNames, _inputs, _outputNames, _outputs);
            output = ReadOutput(_outputs[0]);
        }
        else
        {
            using var results = _session!.Run(_runOptions!, _inputNames, _inputs, _outputNames);
            output = ReadOutput(results[0]);
        }
        OutputSize = output.Length;
        return output;
    }

    public void Dispose()
    {
        _ioBinding?.Dispose();
        _ioBinding = null;
        foreach (var value in _outputs) value.Dispose();
        foreach (var value in _inputs) value.Dispose();
        _outputs = [];
        _inputs = [];
        _runOptions?.Dispose();
        _runOptions = null;
        _session?.Dispose();
        _session = null;
    }

    public DenseTensor<float> GetInputTensor()
    {
        return InputTensor;
    }
}
