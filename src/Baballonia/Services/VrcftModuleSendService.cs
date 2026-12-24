using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using System.Net;

namespace Baballonia.Services;

public class VrcftModuleSendService : OscSendService
{
    public VrcftModuleSendService(ILogger<OscSendService> logger, IOscTarget oscTarget) : base(logger, oscTarget)
    {
        ApplyTarget();

        OscTarget.PropertyChanged += OnTargetChanged;
    }

    private void OnTargetChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(IOscTarget.OutPort) or nameof(IOscTarget.DestinationAddress))
            ApplyTarget();
    }

    private void ApplyTarget()
    {
        // A partially edited or invalid route must not keep sending to the previous consumer.
        UpdateTarget(OscTarget.OutPort is > 0 and <= 65535 &&
            IPAddress.TryParse(OscTarget.DestinationAddress, out var address)
                ? new IPEndPoint(address, OscTarget.OutPort) : null);
    }

    public override void Dispose()
    {
        OscTarget.PropertyChanged -= OnTargetChanged;
        base.Dispose();
    }
}
