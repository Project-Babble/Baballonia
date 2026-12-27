using OscCore;
using System.Collections.Generic;

namespace Baballonia.Helpers;

public static class OscHelper
{
    public static List<OscMessage> ExtractMessages(OscPacket packet)
    {
        var messages = new List<OscMessage>();
        ExtractMessages(packet, messages);
        return messages;
    }

    private static void ExtractMessages(OscPacket packet, List<OscMessage> messages)
    {
        if (packet is OscMessage msg)
        {
            messages.Add(msg);
        }
        else if (packet is OscBundle bundle)
        {
            foreach (var innerPacket in bundle)
                ExtractMessages(innerPacket, messages);
        }
    }
}
