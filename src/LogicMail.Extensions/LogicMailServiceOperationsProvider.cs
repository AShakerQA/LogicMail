using System.Collections.Concurrent;
using System.Net;
using Azure.Identity;
using LogicMail.Extensions.Core;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions;

[ServiceOperationsProvider(Id = ServiceId, Name = ServiceName)]
public sealed partial class LogicMailServiceOperationsProvider : IServiceOperationsProvider
{
    public const string ServiceName = "logicMail";
    public const string ServiceId = "/serviceProviders/" + ServiceName;
    public const string Retrieve = "retrieveMailboxAttachments";
    public const string Complete = "completeMailboxProcessing";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    private readonly Func<MailIdentity, GraphClient> createGraph;

    public LogicMailServiceOperationsProvider()
    {
        var identities = new ConcurrentDictionary<MailIdentity, ManagedIdentityCredential>();
        createGraph = identity => new GraphClient(Http, identities.GetOrAdd(identity,
            static key => new ManagedIdentityCredential(key.ToCredentialId())));
    }

    internal LogicMailServiceOperationsProvider(Func<MailIdentity, GraphClient> factory) => createGraph = factory;

    public string GetBindingConnectionInformation(string operationId, InsensitiveDictionary<JToken> connectionParameters)
        => throw new NotSupportedException("LogicMail is an action-only connector.");

    public async Task<ServiceOperationResponse> InvokeOperation(
        string operationId, InsensitiveDictionary<JToken> connectionParameters, ServiceOperationRequest serviceOperationRequest)
    {
        try
        {
            var retrieve = string.Equals(operationId, Retrieve, StringComparison.OrdinalIgnoreCase);
            if (!retrieve && !string.Equals(operationId, Complete, StringComparison.OrdinalIgnoreCase))
                return Failure("OperationNotSupported", 400);

            var (mailbox, identity) = ReadConnection(connectionParameters);
            connectionParameters.TryGetValue("maxPayloadMB", out var cap);
            int connectionMB = RetrievalLimits.ConnectionCap(cap);
            if (serviceOperationRequest?.Parameters is not { } parameters)
                return Failure("InvalidInput", 400);

            var schema = retrieve ? RetrievalInputs() : CompletionInputs();
            var inputs = new JObject();
            foreach (var pair in parameters)
            {
                // Reject misspelt filters instead of silently broadening selection.
                if (!schema.Properties.ContainsKey(pair.Key))
                    return Failure("InvalidInput", 400);
                inputs.Add(pair.Key, pair.Value);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serviceOperationRequest.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var graph = createGraph(identity);
            var result = retrieve
                ? await Retrieval.RunAsync(graph, mailbox, inputs, timeout.Token, connectionMB)
                : await Completion.RunAsync(graph, mailbox, inputs, timeout.Token);
            result["graphHttpAttempts"] = graph.HttpAttempts;
            result["graphOperationAttempts"] = graph.OperationAttempts;
            return new ServiceOperationResponse(result, HttpStatusCode.OK);
        }
        catch (MailException ex) { return Failure(ex.Code, ex.Status, ex.Reason); }
        catch (OperationCanceledException) { return Failure("CancelledOrTimedOut", 408); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never copy Graph response bodies, token errors or exception text into run history.
            return Failure("InternalError", 500);
        }
    }

    private static (string Mailbox, MailIdentity Identity) ReadConnection(InsensitiveDictionary<JToken>? connection)
    {
        if (connection == null || !connection.TryGetValue("mailbox", out var value) ||
            value?.Type != JTokenType.String || (string?)value is not { Length: > 0 and <= 320 } mailbox ||
            mailbox.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "/\\?#%".Contains(c)) ||
            !(Guid.TryParseExact(mailbox, "D", out _) ||
              mailbox.Split('@') is [{ Length: > 0 }, { Length: > 0 }]))
            throw new MailException("InvalidConnection");

        return (mailbox, MailIdentity.Parse(connection));
    }

    private static ServiceOperationResponse Failure(string code, int status, string? reason = null)
    {
        var message = code switch
        {
            "InvalidConnection" => "Check the mailbox UPN or object ID, optional identity client ID and payload limit (1–50 MB).",
            "InvalidManagedIdentity" => "Select an attached managed identity. Use only one of managedIdentityResourceId or managedIdentityClientId.",
            "InvalidInput" => "Check parameter names, types and limits for this action.",
            "IdentityUnavailable" => "Check the managed identity assignment and Graph access.",
            "LimitExceeded" or "ResponseTooLarge" => "Reduce the scan size or process a smaller set of files.",
            "OperationNotSupported" => "Unknown LogicMail operation.",
            "CancelledOrTimedOut" => "The operation stopped. Check mailbox state before retrying a write.",
            "InvalidGraphResponse" when reason == "InvalidPageLink" =>
                "LogicMail rejected a Graph next-page link. Check the mailbox and collection path.",
            "InvalidGraphResponse" => "Graph returned unexpected data while LogicMail was processing the response.",
            _ => "LogicMail could not complete the request. Check Graph access and mailbox state."
        };
        var error = new JObject { ["code"] = code, ["message"] = message };
        if (reason != null) error["reason"] = reason;
        return new ServiceOperationResponse(new JObject { ["error"] = error }, (HttpStatusCode)status);
    }
}
