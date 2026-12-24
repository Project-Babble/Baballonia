using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Services;

[TestClass]
public class DesktopPathTests
{
    [TestMethod]
    public void MissingDesktopOpenerDoesNotCrashTheLogFolderCommand()
    {
        var path = Path.Combine(Path.GetTempPath(), "Test & Development", "ProjectBabble");
        ProcessStartInfo? request = null;

        Utils.OpenUrl(path, info =>
        {
            request = info;
            throw new Win32Exception(2);
        });

        Assert.IsNotNull(request);
        Assert.IsTrue(request.UseShellExecute);
        Assert.AreEqual(path, request.FileName);
    }

    [TestMethod]
    public void DesktopDataLocationsAreIndependentOfTheWorkingDirectory()
    {
        var config = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolderOption.DoNotVerify);
        Assert.IsTrue(Path.IsPathFullyQualified(Utils.PersistentDataDirectory));
        Assert.AreEqual(Path.Combine(config, "ProjectBabble"), Utils.PersistentDataDirectory);
        Assert.AreEqual(Path.Combine(documents, "ProjectBabble"), Utils.UserAccessibleDataDirectory);
        Assert.AreEqual(Path.Combine(Utils.PersistentDataDirectory, "Models"), Utils.ModelsDirectory);
        Assert.AreEqual(Path.Combine(Utils.PersistentDataDirectory, "ModelData"), Utils.ModelDataDirectory);
    }
}
