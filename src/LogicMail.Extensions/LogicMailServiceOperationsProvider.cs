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
    private readonly Func<Guid?, GraphClient> createGraph;

    public LogicMailServiceOperationsProvider()
    {
        var identities = new ConcurrentDictionary<Guid, ManagedIdentityCredential>();
        createGraph = clientId => new GraphClient(Http, identities.GetOrAdd(clientId ?? Guid.Empty, id =>
            new ManagedIdentityCredential(id == Guid.Empty
                ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(id.ToString()))));
    }

    internal LogicMailServiceOperationsProvider(Func<Guid?, GraphClient> factory) => createGraph = factory;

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

            var (mailbox, clientId) = ReadConnection(connectionParameters);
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
            var graph = createGraph(clientId);
            var result = retrieve
                ? await Retrieval.RunAsync(graph, mailbox, inputs, timeout.Token, connectionMB)
                : await Completion.RunAsync(graph, mailbox, inputs, timeout.Token);
            result["graphHttpAttempts"] = graph.HttpAttempts;
            result["graphOperationAttempts"] = graph.OperationAttempts;
            return new ServiceOperationResponse(result, HttpStatusCode.OK);
        }
        catch (MailException ex) { return Failure(ex.Code, ex.Status); }
        catch (OperationCanceledException) { return Failure("CancelledOrTimedOut", 408); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never copy Graph response bodies, token errors or exception text into run history.
            return Failure("InternalError", 500);
        }
    }

    private static (string Mailbox, Guid? ClientId) ReadConnection(InsensitiveDictionary<JToken>? connection)
    {
        if (connection == null || !connection.TryGetValue("mailbox", out var value) ||
            value?.Type != JTokenType.String || (string?)value is not { Length: > 0 and <= 320 } mailbox ||
            mailbox.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "/\\?#%".Contains(c)) ||
            !(Guid.TryParseExact(mailbox, "D", out _) ||
              mailbox.Split('@') is [{ Length: > 0 }, { Length: > 0 }]))
            throw new MailException("InvalidConnection");

        if (!connection.TryGetValue("managedIdentityClientId", out var clientId))
            return (mailbox, null);
        if (clientId?.Type != JTokenType.String || !Guid.TryParseExact((string?)clientId, "D", out var guid)
            || guid == Guid.Empty)
            throw new MailException("InvalidConnection");
        return (mailbox, guid);
    }

    private static ServiceOperationResponse Failure(string code, int status)
    {
        var message = code switch
        {
            "InvalidConnection" => "Check the mailbox UPN or object ID and optional identity client ID and payload limit (1–50 MB).",
            "InvalidInput" => "Check parameter names, types and limits for this action.",
            "IdentityUnavailable" => "Check the managed identity assignment and Graph access.",
            "LimitExceeded" or "ResponseTooLarge" => "Reduce the scan size or process a smaller set of files.",
            "OperationNotSupported" => "Unknown LogicMail operation.",
            "CancelledOrTimedOut" => "The operation stopped. Check mailbox state before retrying a write.",
            _ => "LogicMail could not complete the request. Check Graph access and mailbox state."
        };
        return new ServiceOperationResponse(new JObject
        {
            ["error"] = new JObject { ["code"] = code, ["message"] = message }
        }, (HttpStatusCode)status);
    }
}
