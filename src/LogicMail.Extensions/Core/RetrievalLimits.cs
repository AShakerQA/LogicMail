using System.Globalization;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

// All sizes are decoded file bytes. MB is decimal in both the designer and connections.json.
internal sealed record RetrievalLimits(int PageSize, int MaxMessages, int MaxAttachments, int MaxBytes, int BatchSize)
{
    internal const int BytesPerMB = 1_000_000;
    internal const int MaxPayloadMB = 50;
    internal const int MessageCeiling = 500;
    internal const int FileCeiling = 500;
    internal const int PageCeiling = 100;
    internal const int BatchCeiling = 20;

    internal static int ConnectionCap(JToken? value)
    {
        // An app setting can resolve to a string even for an integer connection field.
        if (value == null) return MaxPayloadMB;
        if (value.Type is not (JTokenType.Integer or JTokenType.String) ||
            !int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var mb) ||
            mb is < 1 or > MaxPayloadMB)
            throw new MailException("InvalidConnection");
        return mb;
    }

    internal static RetrievalLimits Parse(JObject inputs, int connectionMB)
    {
        int Read(string key, int fallback, int maximum)
        {
            if (inputs[key] is not { } value) return fallback;
            if (value.Type != JTokenType.Integer ||
                !int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ||
                n < 1 || n > maximum)
                throw new MailException("InvalidInput");
            return n;
        }

        if (inputs["maxTotalSizeMB"] != null && inputs["maxTotalBytes"] != null)
            throw new MailException("InvalidInput");
        int mb = Read("maxTotalSizeMB", connectionMB, connectionMB);
        return new RetrievalLimits(
            Read("pageSize", 25, PageCeiling),
            Read("maxMessages", 100, MessageCeiling),
            Read("maxAttachments", 100, FileCeiling),
            Read("maxTotalBytes", mb * BytesPerMB, connectionMB * BytesPerMB),
            Read("batchSize", 10, BatchCeiling));
    }
}
