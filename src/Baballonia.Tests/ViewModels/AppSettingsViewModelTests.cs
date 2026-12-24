using System.Reflection;
using Baballonia.Contracts;
using Baballonia.ViewModels.SplitViewPane;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.ViewModels;

[TestClass]
public sealed class AppSettingsViewModelTests
{
    [TestMethod]
    public void InvalidOscPrefixIsExcludedFromDirectAndBulkSaves()
    {
        const string key = "AppSettings_OSCPrefix";
        var settings = new Mock<ILocalSettingsService>();
        settings.Setup(s => s.ReadSetting(key, "", false)).Returns("/old/");
        using var viewModel = new AppSettingsViewModel(null!, null!, settings.Object,
            Mock.Of<IOscTarget>(t => t.OutPort == 9000), null!, null!, null!, null!,
            Mock.Of<IThemeSelectorService>(), Mock.Of<ICalibrationService>());

        Assert.AreEqual("/old/", viewModel.OscPrefix);
        viewModel.OscPrefix = "/avatar/parameters/";
        viewModel.AdvancedOptions = true;

        settings.Verify(s => s.SaveSetting(key, It.IsAny<string>(), false), Times.Never);
        settings.Verify(s => s.Save(viewModel), Times.Once);
        // LocalSettingsService.Save writes every attributed property, including unchanged fields.
        var prefix = typeof(AppSettingsViewModel).GetProperty(nameof(AppSettingsViewModel.OscPrefix))!;
        Assert.IsNull(prefix.GetCustomAttribute<SavedSettingAttribute>());
    }
}
