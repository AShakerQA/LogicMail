# LogicMail

<img align="left" src="docs/images/logicmail.png" width="64" height="64" alt="LogicMail envelope" />

Native mailbox ingestion connector for Azure Logic Apps Standard, supporting Microsoft Graph attachment retrieval, configurable filtering, batching and bulk message processing.

<br clear="left" />

**LogicMail.Extensions · 0.1.0-preview.1** · [Mailbox to Blob example](examples/README.md) · [MIT](LICENSE)

Use two built-in actions with a destination connector of your choice. Keep delivery in the workflow so a failed upload can prevent a mailbox update.

| Designer action | Operation ID | Result |
|---|---|---|
| Retrieve mailbox attachments | `retrieveMailboxAttachments` | Matching file contents and distinct message IDs |
| Complete mailbox processing | `completeMailboxProcessing` | Per-message results for marking as read, moving, or both |

This preview uses the public Microsoft Graph v1.0 endpoint. Tests use synthetic messages. Real managed identity, designer discovery, Graph behaviour and delivery still need verification on the intended Azure host. There are no triggers, background jobs or hosted services in the package.

## Build the preview

Use the .NET 10 SDK selected by `global.json` and Python 3. The extension targets .NET 8. The sample and tests target .NET 10. The Workflows SDK restores several gigabytes on a clean machine.

```sh
dotnet test LogicMail.sln -c Release
python3 tests/test_sample.py
dotnet build examples/LogicApp -c Release
dotnet pack src/LogicMail.Extensions -c Release -o artifacts/feed
python3 scripts/check_preview.py
```

The last command installs the local package into a temporary copy of the sample, checks the DLL hash and verifies a single startup entry in `bin/extensions.json`. No publishing or Azure credentials are involved. The pinned SDK can produce MSB3246 for its bundled `sentsepall.dll` and NETSDK1188 for ICU resource locales. Verify the host before use.

For the quickest trial, build the [sample project](examples/LogicApp/LogicApp.csproj) directly. For a package-based Standard project, add `artifacts/feed` as a local NuGet source and use the exact version below in place of the project reference. Build and deploy the whole compatible application, including its dependencies and generated registration metadata.

```xml
<PackageReference Include="LogicMail.Extensions" Version="[0.1.0-preview.1]" />
```

## Connect a test mailbox

Choose **Built-in → LogicMail** in the Standard designer. Supply a mailbox UPN or object ID. Omit `managedIdentityClientId` for the system-assigned identity. For a user-assigned identity attached to the host, supply its **client ID** as a GUID. The connector only uses managed identity and does not fall back to developer credentials.

Merge this entry under `serviceProviderConnections` in `connections.json`. The connection parameter set name follows the Workflows SDK convention.

```json
{
  "logicMail": {
    "displayName": "Test mailbox",
    "parameterSetName": "connectionString",
    "parameterValues": {
      "mailbox": "@appsetting('LogicMail_Mailbox')"
    },
    "serviceProvider": { "id": "/serviceProviders/logicMail" }
  }
}
```

Use a dedicated test mailbox with **Mail.Read** access. Enable **Mail.ReadWrite** only to test completion. Scope access using [Exchange Online application RBAC](https://learn.microsoft.com/graph/auth-limit-mailbox-access). Review existing organisation-wide grants since permissions are additive. The mailbox field and sender filter are configuration, not access controls.

## Retrieve mailbox attachments

The action accepts the following fields in `inputs.parameters`. Use native JSON booleans, numbers and arrays, including when rendering the workflow with Terraform. Omit unused fields.

| Parameter | Default | Behaviour |
|---|---|---|
| `folderId` | `inbox` | Folder ID or well-known name within the configured mailbox |
| `unreadOnly` | true | Apply an unread filter on Graph |
| `excludeInline` | true | Use the Graph attachment filter and skip inline files |
| `senders` | [] | Exact From addresses, case-insensitive |
| `subjectContains` | omitted | Case-insensitive literal substring, up to 256 characters |
| `allowedExtensions` | [] | Case-insensitive suffixes such as `[".csv",".xlsx"]` |
| `pageSize` | 25 | 1–100 messages per page |
| `maxMessages` | 25 | 1–100 messages scanned before local filters |
| `maxAttachments` | 50 | 1–500 matching file attachments |
| `maxTotalBytes` | 10485760 | 1–10485760 total bytes before Base64 encoding |
| `batchSize` | 10 | 1–20 requests per retrieval batch |

The connector follows same-collection paging links within the scan budget. It requests attachment metadata first and batches content requests for eligible files. Embedded messages and reference attachments are skipped. A failed read, malformed file, or exceeded file/byte limit fails the retrieval instead of returning a partial set for acknowledgement. Reduce the scan window or isolate oversized messages. The preview buffers responses in memory and caps each Graph response at 16 MiB.

The output body contains `messagesScanned`, `totalBytes`, `hasMoreMessages`, `messageIds` and `attachments`. Each file exposes `messageId`, `attachmentId`, `fileName`, `size` in decoded bytes and `contentBytes` in Base64. Only messages contributing a matching file appear in `messageIds`. Treat mail and filenames as untrusted. Protect run history, use secure inputs and outputs, and avoid using filenames as destination paths.

**Scan boundary.** `hasMoreMessages` signals more mail beyond this run. There is no persistent cursor. New runs start at the first page. Repeated unmatched mail can prevent later messages being reached. Use a dedicated folder and check this signal during testing.

## Complete mailbox processing

Pass `messageIds` only after confirming delivery of **every required file** for those messages. Enable `markAsRead`, supply a `destinationFolderId` (ID or well-known folder), or do both. The action validates at most 100 supplied IDs, deduplicates case-sensitively, and accepts an empty array as a no-op when a mode is selected.

```json
{
  "messageIds": "@body('Retrieve')['messageIds']",
  "markAsRead": true,
  "destinationFolderId": "archive"
}
```

Moves act on the entire email, including excluded attachments. If requested, marking happens first. Only successful marks proceed to move. The two writes are independent. A failed move can leave a read email in the original folder.

**Check `allSucceeded` even when the action succeeds.** The response includes `successful`, `failed` and `results` with original and moved IDs, mark and move statuses and available HTTP codes. Status values are `Succeeded`, `Failed`, `Unknown`, `NotRequested` and `NotAttempted`. Lost responses may mean Graph applied a change. Disable automatic action retries for completion, reconcile ambiguous outcomes and retry only outstanding work. A move can change the message ID. This connector provides no distributed transaction or exactly-once guarantee.

## Measure a run

Both actions expose `graphHttpAttempts` and `graphOperationAttempts`. They count attempted Graph sends and the operations inside them, including retries. They exclude identity and destination calls. Each action has a 90-second cancellation budget. For HTTP 429, the connector respects Retry-After within that budget and retries up to twice at each level. It resubmits only throttled batch members. Independent runs may still contend for mailbox capacity.

The synthetic fixture uses 100 messages, five one-byte files per message, 25 messages per page and batches of 20. Retrieval needs 4 message requests, 5 metadata batches and 25 content batches. That is **34 simulated HTTP requests for 604 operations**, before any completion or Blob calls. This measures the call pattern, not live throughput. Graph can throttle subrequests individually.

See [Graph batching](https://learn.microsoft.com/graph/json-batching), [throttling](https://learn.microsoft.com/graph/throttling), [attachment retrieval](https://learn.microsoft.com/graph/api/attachment-get) and [moving messages](https://learn.microsoft.com/graph/api/message-move).
