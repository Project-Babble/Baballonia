using System;
using System.Linq;
using Baballonia.Contracts;
using Baballonia.NativeVrcft;
using Baballonia.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using VRCFaceTracking;
using VRCFaceTracking.Core.OSC;
using VRCFaceTracking.Core.Params.Data;
using VRCFaceTracking.Core.Params.Expressions;

namespace Baballonia.Tests.Services;

[TestClass]
[DoNotParallelize]
public class NativeVrcftDispatchTests
{
    private static NativeVrcftService CreateService() =>
        new(
            NullLogger<NativeVrcftService>.Instance,
            NullLoggerFactory.Instance,
            Mock.Of<ILocalSettingsService>(),
            Mock.Of<IDispatcherService>());

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DispatchReleasesMessageAfterHandlerReturnsOrThrows(bool fail)
    {
        // Use Core's locally allocated message to exercise disposal without a native parser.
        var message = new OscMessage("/example", typeof(float)) { Value = 0.5f };
        var calls = 0;
        var dispatch = NativeVrcftService.DisposeAfterDispatch(received =>
        {
            calls++;
            Assert.AreSame(message, received);
            Assert.AreNotEqual(IntPtr.Zero, received._meta.Value);
            Assert.AreEqual(0.5f, (float)received.Value);
            if (fail)
                throw new InvalidOperationException();
        });

        if (fail)
            Assert.ThrowsExactly<InvalidOperationException>(() => dispatch(message));
        else
            dispatch(message);

        Assert.AreEqual(1, calls);
        Assert.AreEqual(IntPtr.Zero, message._meta.Value);
    }

    [TestMethod]
    public void FaceMappingsDriveDerivedUnifiedExpressionsForNamedAndIndexedDispatch()
    {
        UnifiedTracking.Data = new UnifiedTrackingData();
        var service = CreateService();
        var indexed = (IIndexedNativeVrcftService)service;
        var faceNames = ParameterSenderService.FaceExpressionMap.Keys.ToList();

        indexed.SetFaceExpression(faceNames.IndexOf("NoseSneerLeft"), 0.42f);
        indexed.SetFaceExpression(faceNames.IndexOf("NoseSneerRight"), 0.53f);
        indexed.SetFaceExpression(faceNames.IndexOf("MouthShrugLower"), 0.64f);
        indexed.SetFaceExpression(faceNames.IndexOf("MouthSmileLeft"), 0.75f);
        indexed.SetFaceExpression(faceNames.IndexOf("MouthSmileRight"), 0.86f);

        var shapes = UnifiedTracking.Data.Shapes;
        Assert.AreEqual(0.42f, shapes[(int)UnifiedExpressions.NoseSneerLeft].Weight);
        Assert.AreEqual(0.42f, shapes[(int)UnifiedExpressions.MouthUpperDeepenLeft].Weight);
        Assert.AreEqual(0.53f, shapes[(int)UnifiedExpressions.NoseSneerRight].Weight);
        Assert.AreEqual(0.53f, shapes[(int)UnifiedExpressions.MouthUpperDeepenRight].Weight);
        Assert.AreEqual(0.64f, shapes[(int)UnifiedExpressions.MouthRaiserLower].Weight);
        Assert.AreEqual(0.64f, shapes[(int)UnifiedExpressions.JawMandibleRaise].Weight);
        Assert.AreEqual(0.75f, shapes[(int)UnifiedExpressions.MouthCornerPullLeft].Weight);
        Assert.AreEqual(0.75f, shapes[(int)UnifiedExpressions.MouthCornerSlantLeft].Weight);
        Assert.AreEqual(0.86f, shapes[(int)UnifiedExpressions.MouthCornerPullRight].Weight);
        Assert.AreEqual(0.86f, shapes[(int)UnifiedExpressions.MouthCornerSlantRight].Weight);

        UnifiedTracking.Data = new UnifiedTrackingData();
        service.SetExpression("NoseSneerLeft", 0.31f);
        service.SetExpression("NoseSneerRight", 0.32f);
        service.SetExpression("MouthShrugLower", 0.33f);
        service.SetExpression("MouthSmileLeft", 0.34f);
        service.SetExpression("MouthSmileRight", 0.35f);

        shapes = UnifiedTracking.Data.Shapes;
        Assert.AreEqual(0.31f, shapes[(int)UnifiedExpressions.MouthUpperDeepenLeft].Weight);
        Assert.AreEqual(0.32f, shapes[(int)UnifiedExpressions.MouthUpperDeepenRight].Weight);
        Assert.AreEqual(0.33f, shapes[(int)UnifiedExpressions.JawMandibleRaise].Weight);
        Assert.AreEqual(0.34f, shapes[(int)UnifiedExpressions.MouthCornerSlantLeft].Weight);
        Assert.AreEqual(0.35f, shapes[(int)UnifiedExpressions.MouthCornerSlantRight].Weight);
    }

    [TestMethod]
    public void EyeExpressionMappingsTieBrowUpToEyeWideAndBrowPinchToEyeBrow()
    {
        UnifiedTracking.Data = new UnifiedTrackingData();
        var service = CreateService();

        service.SetExpression("LeftEyeWiden", 0.7f);
        service.SetExpression("RightEyeWiden", 0.4f);
        service.SetExpression("LeftEyeBrow", 0.6f);
        service.SetExpression("RightEyeBrow", 0.25f);
        service.SetExpression("LeftEyeSquint", 0.5f);
        service.SetExpression("RightEyeSquint", 0.2f);

        var shapes = UnifiedTracking.Data.Shapes;
        Assert.AreEqual(0.7f, shapes[(int)UnifiedExpressions.EyeWideLeft].Weight);
        Assert.AreEqual(0.7f, shapes[(int)UnifiedExpressions.BrowOuterUpLeft].Weight);
        Assert.AreEqual(0.7f, shapes[(int)UnifiedExpressions.BrowInnerUpLeft].Weight);
        Assert.AreEqual(0.4f, shapes[(int)UnifiedExpressions.EyeWideRight].Weight);
        Assert.AreEqual(0.4f, shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight);
        Assert.AreEqual(0.4f, shapes[(int)UnifiedExpressions.BrowInnerUpRight].Weight);

        Assert.AreEqual(0.6f, shapes[(int)UnifiedExpressions.BrowLowererLeft].Weight);
        Assert.AreEqual(0.6f, shapes[(int)UnifiedExpressions.BrowPinchLeft].Weight);
        Assert.AreEqual(0.25f, shapes[(int)UnifiedExpressions.BrowLowererRight].Weight);
        Assert.AreEqual(0.25f, shapes[(int)UnifiedExpressions.BrowPinchRight].Weight);

        Assert.AreEqual(0.5f, shapes[(int)UnifiedExpressions.EyeSquintLeft].Weight);
        Assert.AreEqual(0.2f, shapes[(int)UnifiedExpressions.EyeSquintRight].Weight);

        service.SetExpression("CombinedEyeWiden", 0.9f);
        service.SetExpression("CombinedEyeBrow", 0.8f);
        Assert.AreEqual(0.9f, shapes[(int)UnifiedExpressions.BrowInnerUpLeft].Weight);
        Assert.AreEqual(0.9f, shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight);
        Assert.AreEqual(0.8f, shapes[(int)UnifiedExpressions.BrowPinchLeft].Weight);
        Assert.AreEqual(0.8f, shapes[(int)UnifiedExpressions.BrowPinchRight].Weight);
    }
}
