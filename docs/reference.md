# Action examples and run history

[LogicMail](../README.md) · [Connection settings](preview.md#configure-connectionsjson) · [Troubleshooting](troubleshooting.md)

These examples use a connection named `logicMail` and synthetic IDs and files. The action names in expressions must match the names in your workflow. Use the [complete sample definition](../examples/LogicApp/MailboxToBlob/workflow.json) for a working transfer with a trigger, destination and failure handling.

## Retrieve mailbox attachments

**Operation ID** `retrieveMailboxAttachments` · [Parameters and return values](../README.md#retrieve-mailbox-attachments)

### Allow all file extensions

Omit `allowedExtensions` or use `[]` on all versions. Starting with the next release, you can also use `"allowedExtensions": ["*"]`. These options include files without an extension. Inline attachment settings, message filters and size limits still apply.

Use `[".csv", ".xlsx"]` for specific suffixes. LogicMail rejects null entries, repeated or mixed wildcards and patterns such as `*.csv` or `.*` with `InvalidInput`. When generating a workflow, preserve the standalone `*` before adding dots to extensions.

### Code view

The following action selects non-inline CSV files from unread emails whose subject includes the text `Invoice` followed by a space. The trigger supplies no mailbox or filter values.

```json
{
  "Retrieve_mailbox_attachments": {
    "type": "ServiceProvider",
    "inputs": {
      "parameters": {
        "folderId": "inbox",
        "unreadOnly": true,
        "excludeInline": true,
        "subjectContains": "Invoice ",
        "allowedExtensions": [".csv"],
        "pageSize": 25,
        "batchSize": 20
      },
      "serviceProviderConfiguration": {
        "connectionName": "logicMail",
        "operationId": "retrieveMailboxAttachments",
        "serviceProviderId": "/serviceProviders/logicMail"
      }
    },
    "runtimeConfiguration": { "secureData": { "properties": ["inputs", "outputs"] } },
    "runAfter": {}
  }
}
```

### Raw outputs

The example message contains two matching files. Each file includes its source message ID, and `messageIds` contains that ID once. The examples show the data shape before run history masking. Keep sensitive inputs and outputs protected.

```json
{
  "statusCode": "OK",
  "body": {
    "attachments": [
      {
        "messageId": "m1",
        "attachmentId": "a1",
        "fileName": "north.csv",
        "size": 4,
        "contentBytes": "YSxiCg=="
      },
      {
        "messageId": "m1",
        "attachmentId": "a2",
        "fileName": "south.csv",
        "size": 4,
        "contentBytes": "MSwyCg=="
      }
    ],
    "messageIds": ["m1"],
    "messagesScanned": 1,
    "scanLimitReached": false,
    "capacityReached": false,
    "hasMoreMessages": false,
    "deferredMessages": [],
    "attachmentsDeferred": 0,
    "totalBytes": 8,
    "graphHttpAttempts": 3,
    "graphOperationAttempts": 4
  }
}
```

### Map the outputs

Prefer the designer’s dynamic content. If you use the expression editor, enter the expressions below without a leading `@`. In JSON, prefix each expression with `@`.

| Destination field | Dynamic content | Expression |
| --- | --- | --- |
| **For each** input | **Attachments** | `body('Retrieve_mailbox_attachments')?['attachments']` |
| Filename inside the loop | **File name** | `item()?['fileName']` |
| Binary content inside the loop | Convert **Base64 file content** once | `base64ToBinary(item()?['contentBytes'])` |
| **Delivered message IDs** after the loop | **Message IDs for delivery** | `body('Retrieve_mailbox_attachments')?['messageIds']` |

Treat filenames as untrusted input. Use stable, collision-resistant destination keys. The sample builds a path from both IDs so two files with the same name remain distinct. The encoding is reversible, so protect access to those paths.

## Complete mailbox processing

**Operation ID** `completeMailboxProcessing` · [Parameters and return values](../README.md#complete-mailbox-processing)

### Code view

This example assumes `For_each` succeeds only when all required writes succeed. If the loop handles failures internally, add an explicit success check as in the sample. Select the entire ID array once, outside the loop. If the designer shows individual rows, choose **Switch to input entire array**. Using `first()` would update only one email.

```json
{
  "Complete_mailbox_processing": {
    "type": "ServiceProvider",
    "inputs": {
      "parameters": {
        "messageIds": "@body('Retrieve_mailbox_attachments')?['messageIds']",
        "markAsRead": true
      },
      "serviceProviderConfiguration": {
        "connectionName": "logicMail",
        "operationId": "completeMailboxProcessing",
        "serviceProviderId": "/serviceProviders/logicMail"
      },
      "retryPolicy": { "type": "none" }
    },
    "runtimeConfiguration": { "secureData": { "properties": ["inputs", "outputs"] } },
    "runAfter": { "For_each": ["Succeeded"] }
  }
}
```

### Raw inputs

For the two files delivered above, the connector receives one original message ID.

```json
{
  "serviceProviderConfiguration": {
    "connectionName": "logicMail",
    "operationId": "completeMailboxProcessing",
    "serviceProviderId": "/serviceProviders/logicMail"
  },
  "parameters": {
    "messageIds": ["m1"],
    "markAsRead": true
  }
}
```

### Raw outputs

```json
{
  "statusCode": "OK",
  "body": {
    "allSucceeded": true,
    "successful": 1,
    "failed": 0,
    "results": [
      {
        "messageId": "m1",
        "markStatus": "Succeeded",
        "moveStatus": "NotRequested",
        "markHttpStatus": 200,
        "moveHttpStatus": null,
        "movedMessageId": null
      }
    ],
    "graphHttpAttempts": 1,
    "graphOperationAttempts": 1
  }
}
```

In the next **Condition**, test `body('Complete_mailbox_processing')?['allSucceeded']`. A value of `false` means at least one requested update is incomplete. [Check the affected messages](troubleshooting.md#some-mailbox-updates-are-incomplete) before retrying.

## Graph request counts

Both actions return two counters. **Graph HTTP attempts** (`graphHttpAttempts`) counts sends to Graph. **Graph operation attempts** (`graphOperationAttempts`) counts individual operations, including the members of each batch. Both include retries and exclude identity and destination calls.

The table compares two Azure retrieval runs with the same five emails and four small CSVs per email. Both used `batchSize: 20`. The final row shows a larger offline test with synthetic data.

| Scenario | Page requests | Metadata batches | Content batches | HTTP attempts | Operation attempts |
| --- | ---: | ---: | ---: | ---: | ---: |
| 5 emails, 20 files, page size 25 | 1 | 1 | 1 | 3 | 26 |
| 5 emails, 20 files, page size 2 | 3 | 1 | 1 | 5 | 28 |
| 100 emails, 500 one-byte files, page size 25 | 4 | 5 | 25 | 34 | 604 |

For the three-page run, the 28 operations comprise three page reads, five attachment listings and 20 downloads. **Complete mailbox processing** ran separately after the uploads and returned five successful messages, zero incomplete messages and `allSucceeded: true`.

[Microsoft Graph batching](https://learn.microsoft.com/graph/json-batching) reduces HTTP calls. Graph can still [throttle](https://learn.microsoft.com/graph/throttling) individual operations. Large downloads, extra metadata pages and retries can increase these counts.
