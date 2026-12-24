using System;
using Baballonia.NativeVrcft;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VRCFaceTracking.Core.OSC;

namespace Baballonia.Tests.Services;

[TestClass]
public class NativeVrcftDispatchTests
{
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
}
