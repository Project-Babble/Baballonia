using Baballonia.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Baballonia.Models;

public partial class OscTarget : ObservableValidator, IOscTarget
{
    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    [property: SavedSetting("OSCInPort", 8889)]
    private int _inPort;

    [ObservableProperty]
    [property: SavedSetting("OSCOutPort", 8888)]
    private int _outPort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InPort))] [NotifyPropertyChangedFor(nameof(OutPort))]
    [property: SavedSetting("OSCAddress", "127.0.0.1")]
    private string _destinationAddress;

    public OscTarget(ILocalSettingsService localSettingsService)
    {
        localSettingsService.Load(this);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsConnected)) localSettingsService.Save(this);
        };
    }
}
