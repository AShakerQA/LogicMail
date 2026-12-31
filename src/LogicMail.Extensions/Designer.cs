using LogicMail.Extensions.Core;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Microsoft.WindowsAzure.ResourceStack.Common.Swagger.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions;

public sealed partial class LogicMailServiceOperationsProvider
{
    private const uint Purple = 0x7042C4;
    private static readonly Uri Icon = LoadIcon();

    private static Uri LoadIcon()
    {
        using var resource = typeof(LogicMailServiceOperationsProvider).Assembly.GetManifestResourceStream("LogicMail.svg")!;
        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);
        return new Uri("data:image/svg+xml;base64," + Convert.ToBase64String(bytes.ToArray()));
    }

    public ServiceOperationApi GetService() => new()
    {
        Id = ServiceId, Name = ServiceName, Type = DesignerApiType.ServiceProvider,
        Properties = new ServiceOperationApiProperties
        {
            DisplayName = "LogicMail",
            Description = "Read mailbox attachments and complete delivery using Microsoft Graph and managed identity.",
            Capabilities = [ApiCapability.Actions, ApiCapability.SupportsUserAssignedIdentity],
            BrandColor = Purple, IconUri = Icon,
            // The designer renders every key here as a field, including any extra wrapper.
            ConnectionParameters = new InsensitiveDictionary<ConnectionStringParameters>
            {
                ["mailbox"] = ConnectionField("Mailbox", "Mailbox UPN or directory object ID.",
                    new Constraints { Required = "true" }),
                [MailIdentity.ResourceIdKey] = ConnectionField("Managed identity",
                    "Choose an identity assigned to this Logic App.",
                    new IdentityPickerConstraints { Required = "false" }),
                ["maxPayloadMB"] = ConnectionField("Maximum payload (MB)",
                    "Optional decoded file ceiling per run, 1–50 decimal MB. Defaults to 50.",
                    new Constraints { Required = "false", Default = "50" }, ConnectionStringType.IntegerType)
            }
        }
    };

    // Workflows 1.194.31 has no Editor member. Logic Apps reads this hint from
    // uiDefinition.constraints and supplies the current app's identity list.
    private sealed class IdentityPickerConstraints : Constraints
    {
        [JsonProperty("editor")]
        public string Editor => "identitypicker";
    }

    private static ConnectionStringParameters ConnectionField(string name, string hint, Constraints constraints,
        ConnectionStringType type = ConnectionStringType.StringType) => new()
    {
        Type = type,
        UIDefinition = new UIDefinition
        {
            DisplayName = name, Description = hint, Tooltip = hint, Constraints = constraints
        }
    };

    public IEnumerable<ServiceOperation> GetOperations(bool expandManifest)
    {
        var service = GetService();
        yield return Action(Retrieve, "Retrieve mailbox attachments",
            "Use Attachments in a For each loop to process one file at a time. This action leaves mail unchanged.",
            RetrievalInputs(), RetrievalBody());
        yield return Action(Complete, "Complete mailbox processing",
            "After all files are delivered, mark their messages as read or move them. Check All succeeded.",
            CompletionInputs(), CompletionBody());

        ServiceOperation Action(string name, string title, string description, SwaggerSchema inputs, SwaggerSchema body)
        {
            var operation = new ServiceOperation
            {
                Id = name, Name = name, Type = name,
                Properties = new ServiceOperationProperties
                {
                    Api = service.GetFlattenedApi(), Summary = title, Description = description,
                    OperationType = OperationType.ServiceProvider, Visibility = Visibility.Important,
                    BrandColor = Purple, IconUri = Icon
                }
            };
            if (!expandManifest) return operation;
            body.Properties["graphHttpAttempts"] = Number("Graph HTTP attempts");
            body.Properties["graphOperationAttempts"] = Number("Graph operation attempts");
            return operation.CloneWithManifest(new ServiceOperationManifest
            {
                Connector = service,
                ConnectionReference = new ConnectionReferenceFormat
                {
                    ReferenceKeyFormat = ConnectionReferenceKeyFormat.ServiceProvider
                },
                InputsLocation = [InputsLocation.Inputs, InputsLocation.Parameters],
                Settings = new OperationManifestSettings
                {
                    SecureData = new OperationManifestSettingWithOptions<SecureDataOptions>()
                },
                Inputs = inputs, Outputs = ObjectSchema(new() { ["body"] = body })
            });
        }
    }

    private static SwaggerSchema ObjectSchema(OrdinalDictionary<SwaggerSchema> fields, params string[] required) =>
        new() { Type = SwaggerSchemaType.Object, Properties = fields, Required = required };

    private static SwaggerSchema Text(string title, string? hint = null) =>
        new() { Type = SwaggerSchemaType.String, Title = title, Description = hint };

    private static SwaggerSchema Flag(string title, string? hint = null) =>
        new() { Type = SwaggerSchemaType.Boolean, Title = title, Description = hint };

    private static SwaggerSchema Number(string title) => new() { Type = SwaggerSchemaType.Integer, Title = title };

    private static SwaggerSchema Limit(string title, int initial, int maximum) =>
        new() { Type = SwaggerSchemaType.Integer, Title = title, Default = initial, Minimum = 1, Maximum = maximum };

    private static SwaggerSchema ListOf(string title, SwaggerSchema item, string? hint = null) =>
        new() { Type = SwaggerSchemaType.Array, Title = title, Items = item, Description = hint };

    private static SwaggerSchema RetrievalInputs() => ObjectSchema(new()
    {
        ["folderId"] = Text("Folder ID", "Folder ID or well-known name. Defaults to inbox."),
        ["unreadOnly"] = Flag("Unread only", "Defaults to true."),
        ["excludeInline"] = Flag("Exclude inline files", "Defaults to true."),
        ["allowedExtensions"] = ListOf("Allowed extensions", Text("Extension", "Enter .csv or another dotted suffix."),
            "Leave empty or enter * alone to allow all file names. Patterns such as *.csv are unsupported."),
        ["senders"] = ListOf("From addresses", Text("Exact email address")),
        ["subjectContains"] = Text("Subject contains", "Case-insensitive literal substring."),
        ["pageSize"] = Limit("Messages per page", 25, RetrievalLimits.PageCeiling),
        ["maxMessages"] = Limit("Maximum messages to scan", 100, RetrievalLimits.MessageCeiling),
        ["maxAttachments"] = Limit("Maximum files", 100, RetrievalLimits.FileCeiling),
        ["maxTotalSizeMB"] = new()
        {
            Type = SwaggerSchemaType.Integer, Title = "Maximum file content per run (MB)",
            Description = "Optional decimal MB up to the connection ceiling. Graph size estimates can include overhead.",
            Minimum = 1, Maximum = RetrievalLimits.MaxPayloadMB
        },
        ["maxTotalBytes"] = new()
        {
            Type = SwaggerSchemaType.Integer, Title = "Maximum file content per run (bytes)",
            Description = "Optional byte limit applied to Graph size estimates. Omit the MB limit when using this field.",
            Minimum = 1, Maximum = RetrievalLimits.MaxPayloadMB * RetrievalLimits.BytesPerMB
        },
        ["allowOutOfOrder"] = new()
        {
            Type = SwaggerSchemaType.Boolean, Title = "Allow out-of-order delivery", Default = false,
            Description = "By default stop at the first email that cannot fit. Enable to look for smaller later emails."
        },
        ["batchSize"] = Limit("Requests per Graph batch", 10, RetrievalLimits.BatchCeiling)
    });

    private static SwaggerSchema RetrievalBody() => ObjectSchema(new()
    {
        ["attachments"] = ListOf("Attachments", ObjectSchema(new()
        {
            ["messageId"] = Text("Message ID"), ["attachmentId"] = Text("Attachment ID"),
            ["fileName"] = Text("File name"), ["size"] = Number("File size in bytes"),
            ["contentBytes"] = Text("Base64 file content", "Use base64ToBinary for binary destinations.")
        }), "Use this array in For each. Each item contains one file and its source message ID."),
        ["messageIds"] = ListOf("Message IDs for delivery", Text("Single message ID"),
            "One ID per returned email. Pass this list to Complete mailbox processing after all files are delivered."),
        ["messagesScanned"] = Number("Messages scanned"), ["totalBytes"] = Number("Total bytes"),
        ["scanLimitReached"] = Flag("More mail beyond scan window"),
        ["capacityReached"] = Flag("Messages deferred by file or size limits"),
        ["hasMoreMessages"] = Flag("More mail to check", "Includes deferred messages and mail beyond this scan."),
        ["attachmentsDeferred"] = Number("Known deferred files"),
        ["deferredMessages"] = ListOf("Deferred messages", ObjectSchema(new()
        {
            ["messageId"] = Text("Deferred message ID"), ["attachmentCount"] = Number("Matching files"),
            ["totalBytes"] = Number("Estimated bytes for deferred files"), ["reason"] = Text("Deferral reason")
        }))
    });

    private static SwaggerSchema CompletionInputs() => ObjectSchema(new()
    {
        ["messageIds"] = new()
        {
            Type = SwaggerSchemaType.Array, Title = "Delivered message IDs", Items = Text("Single message ID"),
            Description = "Select Message IDs for delivery from Retrieve mailbox attachments after all uploads succeed.",
            // Item mode filters the picker to strings. Open the whole-array editor so
            // the designer can bind Retrieve's messageIds once, outside the file loop.
            Extensions = new() { ["x-ms-editor-options"] = new JObject { ["initialMode"] = "array" } }
        },
        ["markAsRead"] = Flag("Mark as read", "Defaults to false. Select this or supply a destination."),
        ["destinationFolderId"] = Text("Destination folder ID", "Folder ID or well-known folder name.")
    }, "messageIds");

    private static SwaggerSchema CompletionBody() => ObjectSchema(new()
    {
        ["allSucceeded"] = Flag("All succeeded"),
        ["successful"] = Number("Successful messages"), ["failed"] = Number("Incomplete messages"),
        ["results"] = ListOf("Results", ObjectSchema(new()
        {
            ["messageId"] = Text("Original message ID"), ["movedMessageId"] = Text("Moved message ID"),
            ["markStatus"] = Text("Mark status"), ["moveStatus"] = Text("Move status"),
            ["markHttpStatus"] = Number("Mark HTTP status"), ["moveHttpStatus"] = Number("Move HTTP status")
        }))
    });
}
