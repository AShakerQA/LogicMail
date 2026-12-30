# LogicMail

<img align="left" src="docs/images/logicmail.png" width="64" height="64" alt="LogicMail envelope" />

Native mailbox ingestion connector for Azure Logic Apps Standard, supporting Microsoft Graph attachment retrieval, configurable filtering, batching and bulk message processing.

<br clear="left" />

**LogicMail.Extensions · 0.1.0-preview.1** · [Mailbox to Blob example](examples/README.md) · [MIT](LICENSE)

Use **Retrieve mailbox attachments** with the destination connector of your choice. Add **Complete mailbox processing** only if you want to update the mailbox after delivery.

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

The **LogicMail-preview** CI artifact contains the NuGet package and the verified `LogicMail.Extensions.dll`. The DLL requires a compatible Standard host with dependencies and startup registration.

The last command installs the local package into a temporary copy of the sample, checks the DLL hash and verifies a single startup entry in `bin/extensions.json`. No publishing or Azure credentials are involved. The pinned SDK can produce MSB3246 for its bundled `sentsepall.dll` and NETSDK1188 for ICU resource locales. Verify the host before use.

For the quickest trial, build the [sample project](examples/LogicApp/LogicApp.csproj) directly. For a package-based Standard project, add `artifacts/feed` as a local NuGet source and use the exact version below in place of the project reference. Build and deploy the whole compatible application, including its dependencies and generated registration metadata.

```xml
<PackageReference Include="LogicMail.Extensions" Version="[0.1.0-preview.1]" />
```

## Connect a test mailbox

Choose **Built-in → LogicMail → Retrieve mailbox attachments** and create a connection. Choose a name, then configure the three fields below. Both actions can reuse the same connection. Authentication belongs to the connection. The Graph audience is fixed.

| Field | What to enter |
|---|---|
| Mailbox | The test mailbox's UPN or directory object ID |
| Managed identity | Select the system-assigned identity or the name of a user-assigned identity attached to the Standard app |
| Maximum payload (MB) | Optional ceiling for decoded files per run, from 1 to 50 decimal MB |

The [designer's identity picker](https://github.com/Azure/LogicAppsUX/blob/main/libs/designer/src/lib/ui/panel/connectionsPanel/createConnection/formInputs/universalConnectionParameter.tsx#L96-L103) uses [the app's attached identities](https://github.com/Azure/LogicAppsUX/blob/main/libs/logic-apps-shared/src/utils/src/lib/helpers/connections.ts#L240-L260). Check the selected identity before saving, especially when the app has multiple identities. If none appear, check the assignments on the Logic App and reopen the designer. LogicMail makes no subscription listing requests.

**Updating the previous binary preview.** The startup registration and assembly version are unchanged. In a compatible dev app, keep a backup of the previous deployment, deploy the updated DLL through your existing deployment process, then reopen the designer after the host loads. Create a fresh connection if the earlier one saved a single `AdditionalParameters` field. Check the saved identity before running a read-only test. The portal version and the app's identity permissions still need live verification.

### Configuring a connection through deployment

For system-assigned authentication, merge this entry under `serviceProviderConnections` in `connections.json`. Preserve existing connections.

```json
{
  "logicMail": {
    "displayName": "Test mailbox",
    "parameterSetName": "connectionString",
    "parameterValues": {
      "mailbox": "@appsetting('LogicMail_Mailbox')",
      "maxPayloadMB": 50
    },
    "serviceProvider": { "id": "/serviceProviders/logicMail" }
  }
}
```

For a user-assigned identity, add `managedIdentityResourceId` to `parameterValues` with its full resource ID. For example, a Terraform template can supply the identity resource's `.id` output. The designer saves this value when a user-assigned identity is selected.

```json
{
  "mailbox": "@appsetting('LogicMail_Mailbox')",
  "managedIdentityResourceId": "/subscriptions/12345678-1111-2222-3333-123456789abc/resourceGroups/example/providers/Microsoft.ManagedIdentity/userAssignedIdentities/mail-reader",
  "maxPayloadMB": 50
}
```

The earlier `managedIdentityClientId` GUID setting remains valid for existing deployments. Supply only one identity field. For system-assigned authentication omit both fields entirely. An invalid or conflicting selection fails before any Graph call. The connector never falls back to another credential.

The default 50 MB ceiling is a LogicMail preview guardrail. Choose a lower ceiling for hosts with less memory or tighter downstream limits.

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
| `maxMessages` | 100 | 1–500 messages scanned before local filters |
| `maxAttachments` | 100 | 1–500 matching files returned per run |
| `maxTotalSizeMB` | omitted | Optional lower size limit, 1 MB up to the connection ceiling. 1 MB = 1,000,000 bytes |
| `maxTotalBytes` | omitted | Byte limit, 1 up to the connection ceiling. Use only when `maxTotalSizeMB` is omitted |
| `allowOutOfOrder` | false | Enable to skip an email that cannot fit and consider later eligible messages |
| `batchSize` | 10 | 1–20 requests per retrieval batch |

### Choose the right array in the designer

If one email has three matching files, **Attachments** contains three items and **Message IDs for delivery** contains one ID. Retrieval leaves the email unchanged.

1. In **For each**, select **Attachments** from Retrieve. The expression equivalent is `body('Retrieve_mailbox_attachments')?['attachments']` when using the default action name.
2. Add your destination action inside the loop. For a Blob test with a known, unique filename, use **Upload blob to storage container**. Set **Blob name** to `item()?['fileName']` and **Content** to `base64ToBinary(item()?['contentBytes'])` in the expression editor. Use collision-safe names for real transfers.
3. To update the mailbox, add **Complete mailbox processing** after the loop. Run it only when all required uploads succeeded. In **Delivered message IDs**, select **Message IDs for delivery** once. If the designer shows an item row, choose **Switch to input entire array** first. The equivalent expression is `body('Retrieve_mailbox_attachments')?['messageIds']`.

### Ordering and recurring runs

LogicMail asks Graph for messages in ascending `receivedDateTime` order. Graph determines the order of ties. The connector follows same-collection page links within the scan budget and keeps each email's matching files together. Embedded messages and reference attachments are skipped. Exact fits are accepted. A full run returns the files selected so far and only their distinct `messageIds`.

For example, set `maxTotalSizeMB` to 25. Three emails arrive in order with 15, 12 and 4 MB of matching files. With successful delivery and completion after each run, the two modes behave as follows.

| Setting | First run | Next run |
|---|---|---|
| Default `allowOutOfOrder: false` | 15 MB | 12 MB, then 4 MB |
| Opt-in `allowOutOfOrder: true` | 15 MB, then 4 MB | 12 MB |

For ordered delivery, serialize workflow runs and destination writes. Call **Complete mailbox processing** only after all required files have been delivered. With `unreadOnly: true`, mark the delivered messages as read or move them out of the source folder. Unacknowledged messages remain eligible on the next recurrence. Repeated delivery is possible after failures. Use stable destination keys and one consumer per folder. The [test workflow](examples/README.md) keeps mailbox writes off until explicitly enabled.

**A single message can block the queue.** Five files with a combined Graph size of 25 MB fit exactly in an empty 25 MB run. A larger group stays unread and blocks later mail in ordered mode until you raise the limit or handle that email separately. The connector never acknowledges a subset of a message.

### Output and diagnostics

The body contains `messagesScanned`, `totalBytes`, `messageIds` and `attachments`. Each file has `messageId`, `attachmentId`, `fileName`, `size` in decoded bytes and `contentBytes` in Base64. Treat mail and filenames as untrusted. Protect run history, use secure inputs and outputs, and avoid using filenames as destination paths.

- `scanLimitReached` signals more mail beyond the scan window. `capacityReached` signals a known deferral. `hasMoreMessages` is true if either applies.
- `deferredMessages` lists known deferrals with `messageId`, `attachmentCount`, `totalBytes` and `reason`. Here `totalBytes` is the sum of Graph's estimates for the files that remain undownloaded. `attachmentsDeferred` counts their matching files. Ordered selection stops at the first deferral, so these counts exclude unexamined mail.
- `ByteLimit` and `AttachmentLimit` indicate that the message can fit in a fresh run. `MessageTooLarge` and `TooManyAttachments` require different limits or separate handling.

Each run starts at the first page. There is no persistent cursor. Unmatched mail can fill the scan window. Monitor repeated runs with no progress and avoid looping solely on `hasMoreMessages`.

### Content limits

LogicMail reserves space using Graph's attachment sizes before downloading. These can include [attachment property overhead](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtagattachsize-canonical-property). A message near the limit may be deferred even if the raw files would fit. Allow a margin when setting a limit. The returned file `size` and top-level `totalBytes` count actual decoded bytes.

Small files share JSON batches of up to 2 MB of reserved file content. Larger files use individual Graph `/$value` downloads. LogicMail checks Base64, enforces the raw HTTP `Content-Length` when present and rejects any file exceeding its reservation. Failed downloads return no completion IDs. Each Graph JSON response is limited to 16 MiB. The returned Base64 payload is buffered in memory and takes roughly one third more space than the raw files, plus metadata.

## Complete mailbox processing

Pass `messageIds` only after confirming delivery of **every required file** for those messages. Enable `markAsRead`, supply a `destinationFolderId` (ID or well-known folder), or do both. The action validates at most 500 supplied IDs, deduplicates case-sensitively, and accepts an empty array as a no-op when a mode is selected.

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
