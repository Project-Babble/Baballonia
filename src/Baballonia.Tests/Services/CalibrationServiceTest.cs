using System.Collections.Generic;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Services;
using Baballonia.Services.Calibration;
using JetBrains.Annotations;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.Services;

[TestClass]
[TestSubject(typeof(CalibrationService))]
public class CalibrationServiceTest
{
    private Mock<ILocalSettingsService> _localSettingsMock;
    private CalibrationService _calibrationService;

    [TestInitialize]
    public void Setup()
    {
        _localSettingsMock = new Mock<ILocalSettingsService>();
        _calibrationService = new CalibrationService(_localSettingsMock.Object);
    }

    [TestCleanup]
    public void Cleanup() => _calibrationService.Dispose();

    [TestMethod]
    public void SetExpression_SetsCorrectLowerAndUpperValues()
    {
        var expression = "JawOpenLower";
        var expectedLower = 0.3f;

        _calibrationService.SetExpression(expression, expectedLower);
        var result = _calibrationService.GetExpressionSettings("JawOpen");

        Assert.AreEqual(expectedLower, result.Lower);
        Assert.AreEqual(1.0f, result.Upper); // default upper
    }

    [TestMethod]
    public void SetExpression_UpperValueOverridesCorrectly()
    {
        _calibrationService.SetExpression("JawOpenLower", 0.2f);
        _calibrationService.SetExpression("JawOpenUpper", 0.8f);

        var result = _calibrationService.GetExpressionSettings("JawOpen");

        Assert.AreEqual(0.2f, result.Lower);
        Assert.AreEqual(0.8f, result.Upper);
    }

    [TestMethod]
    public void ResetValues_ResetsAllToDefaults()
    {
        _calibrationService.SetExpression("JawOpenLower", 0.5f);
        _calibrationService.SetExpression("JawOpenUpper", 0.6f);

        _calibrationService.ResetValues();

        var result = _calibrationService.GetExpressionSettings("JawOpen");

        Assert.AreEqual(0f, result.Lower);
        Assert.AreEqual(1f, result.Upper);
    }

    [TestMethod]
    public void AutoCalibration_ExpandsBothFeedsAndCoalescesSaves()
    {
        _calibrationService.ResetAutoCalibration();
        _calibrationService.AutoCalibrationEnabled = true;
        _localSettingsMock.Invocations.Clear();

        var seed = _calibrationService.GetExpressionSettings("CheekPuffLeft");
        Parallel.Invoke(
            () =>
            {
                for (int i = 0; i < 100; i++)
                    _calibrationService.UpdateAutoCalibration(new([0.15f, 0.9f], null));
            },
            () =>
            {
                for (int i = 0; i < 100; i++)
                    _calibrationService.UpdateAutoCalibration(new(null, [1f, 1f, 0.8f, 1f, 1f, 0.1f]));
            });

        // The sender may still hold a reference from before the callback.
        Assert.AreEqual(0.5f, seed.Lower);
        Assert.AreEqual(0.15f, _calibrationService.GetExpressionSettings("CheekPuffLeft").Lower);
        Assert.AreEqual(0.9f, _calibrationService.GetExpressionSettings("CheekPuffRight").Upper);
        Assert.AreEqual(0.8f, _calibrationService.GetExpressionSettings("LeftEyeLid").Upper);
        Assert.AreEqual(0.1f, _calibrationService.GetExpressionSettings("RightEyeLid").Lower);
        Assert.AreEqual(-1f, _calibrationService.GetExpressionSettings("LeftEyeX").Lower);

        _calibrationService.FlushPendingSettings();
        _calibrationService.UpdateAutoCalibration(new([0.15f, 0.9f], null));
        _calibrationService.FlushPendingSettings();
        _localSettingsMock.Verify(x => x.SaveSetting("CalibrationParams",
            It.IsAny<Dictionary<string, CalibrationParameter>>(), false), Times.Once);
    }

    [TestMethod]
    public void AutoCalibration_DisableAndDisposeFlushAndStopLearning()
    {
        _calibrationService.ResetAutoCalibration();
        _calibrationService.AutoCalibrationEnabled = true;
        _localSettingsMock.Invocations.Clear();

        _calibrationService.UpdateAutoCalibration(new([0.25f], null));
        _calibrationService.AutoCalibrationEnabled = false;
        _calibrationService.UpdateAutoCalibration(new([0.1f], null));
        Assert.AreEqual(0.25f, _calibrationService.GetExpressionSettings("CheekPuffLeft").Lower);
        _localSettingsMock.Verify(x => x.SaveSetting("CalibrationParams",
            It.IsAny<Dictionary<string, CalibrationParameter>>(), false), Times.Once);

        _calibrationService.AutoCalibrationEnabled = true;
        _calibrationService.UpdateAutoCalibration(new([0.9f], null));
        _calibrationService.Dispose();
        _calibrationService.UpdateAutoCalibration(new([1f], null));
        Assert.AreEqual(0.9f, _calibrationService.GetExpressionSettings("CheekPuffLeft").Upper);
        _localSettingsMock.Verify(x => x.SaveSetting("CalibrationParams",
            It.IsAny<Dictionary<string, CalibrationParameter>>(), false), Times.Exactly(2));
    }

    [TestMethod]
    public void AutoCalibration_SeedAndNonFiniteSamplesProduceFiniteValues()
    {
        _calibrationService.ResetAutoCalibration();
        _calibrationService.AutoCalibrationEnabled = true;
        _calibrationService.UpdateAutoCalibration(new([float.NaN], [0f, 0f, float.PositiveInfinity]));
        var range = _calibrationService.GetExpressionSettings("LeftEyeLid");
        Assert.AreEqual(0.5f, range.Upper);
        Assert.AreEqual(0.5f, 0.5f.Remap(range.Lower, range.Upper, range.Min, range.Max));
        Assert.AreEqual(0f, float.NaN.Remap(0, 1, 0, 1));
        Assert.AreEqual(0.5f, 0.25f.Remap(0, 0.5f, 0, 1));
    }
}
