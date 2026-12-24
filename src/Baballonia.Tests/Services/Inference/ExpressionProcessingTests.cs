using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Services.Calibration;
using Baballonia.Services.Inference.Filters;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class ExpressionProcessingTests
{
    [TestMethod]
    public void OwnedFilterReusesOnlyTheCurrentResultAndKeepsPrivateHistory()
    {
        var filter = new OneEuroFilter([0f, 0f, 0f], minCutoff: 0.5f, beta: 3f);
        float[] first = [1f, -1f, 0f];
        Assert.AreSame(first, filter.FilterOwned(first));
        Assert.AreEqual(-first[0], first[1]);
        Assert.IsTrue(first[0] is > 0f and <= 1f);

        // A caller changing a returned buffer cannot poison the next result.
        first[2] = float.NaN;
        var retained = (float[])first.Clone();
        float[] second = [0f, 0f, 0f];
        Assert.AreSame(second, filter.FilterOwned(second));
        Assert.AreEqual(0f, second[2]);
        Assert.AreEqual(-second[0], second[1]);
        CollectionAssert.AreEqual(retained, first);
        Assert.Throws<ArgumentException>(() => filter.FilterOwned([1f]));
    }

    [TestMethod]
    public void IndexedCalibrationPreservesEveryChannelAndSavesNamedSnapshots()
    {
        var local = new Mock<ILocalSettingsService>();
        var loaded = new ConcurrentDictionary<string, CalibrationParameter>();
        loaded["RightEyeX"] = new CalibrationParameter(-0.8f, 0.9f, -1f, 1f);
        local.Setup(s => s.ReadSetting<ConcurrentDictionary<string, CalibrationParameter>?>(
            "CalibrationParams", null, false)).Returns(loaded);
        Dictionary<string, CalibrationParameter>? snapshot = null;
        local.Setup(s => s.SaveSetting("CalibrationParams", It.IsAny<Dictionary<string, CalibrationParameter>>(), false))
            .Callback<string, Dictionary<string, CalibrationParameter>, bool>((_, parameters, _) => snapshot = parameters);
        using var service = new CalibrationService(local.Object) { AutoCalibrationEnabled = true };
        service.ResetAutoCalibration();
        var names = ParameterSenderService.FaceExpressionMap.Keys.ToArray();
        var face = Enumerable.Range(0, names.Length).Select(i => 0.51f + i * 0.01f).ToArray();
        service.UpdateAutoCalibration(new(face, [1f, 1f, 0.3f, 1f, 1f, 0.7f]));
        service.FlushPendingSettings();
        Assert.IsNotNull(snapshot);
        for (int i = 0; i < names.Length; i++)
        {
            Assert.AreEqual(face[i], service.GetExpressionSettings(names[i]).Upper);
            Assert.AreEqual(face[i], snapshot[names[i]].Upper);
        }
        Assert.AreEqual(0.3f, snapshot["LeftEyeLid"].Lower);
        Assert.AreEqual(0.7f, snapshot["RightEyeLid"].Upper);
        Assert.AreEqual(-0.8f, snapshot["RightEyeX"].Lower);
        Assert.AreEqual(-1f, snapshot["LeftEyeX"].Lower);
        Assert.AreEqual(0f, snapshot["RightEyeY"].Lower);
        Assert.AreEqual(1f, snapshot["LeftEyeBrow"].Upper);
        var saved = snapshot;
        service.ResetMaximums();
        Assert.AreEqual(1f, service.GetExpressionSetting(names[^1] + "Upper"));
        Assert.AreEqual(face[^1], saved[names[^1]].Upper);
    }
}
