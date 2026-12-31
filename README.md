# LogicMail

[![NuGet](https://img.shields.io/nuget/vpre/LogicMail.Extensions?color=blue)](https://www.nuget.org/packages/LogicMail.Extensions)
[![Downloads](https://img.shields.io/nuget/dt/LogicMail.Extensions?color=brightgreen)](https://www.nuget.org/packages/LogicMail.Extensions)
[![Preview](https://github.com/AShakerQA/LogicMail/actions/workflows/preview.yml/badge.svg?branch=main)](https://github.com/AShakerQA/LogicMail/actions/workflows/preview.yml)
[![License](https://img.shields.io/badge/license-MIT-purple)](https://github.com/AShakerQA/LogicMail/blob/main/LICENSE)

<img align="left" src="docs/images/logicmail.png" width="64" height="64" alt="LogicMail envelope" />

LogicMail adds two built-in actions to **Azure Logic Apps Standard**. Retrieve file attachments from a Microsoft 365 mailbox, deliver them with your choice of connector, then mark the source messages as read or move them. Both actions use Microsoft Graph v1.0 and the logic app’s managed identity.

<br clear="left" />

**[LogicMail.Extensions · 0.1.0-preview.1](https://www.nuget.org/packages/LogicMail.Extensions/0.1.0-preview.1)** · [Install the preview](docs/preview.md) · [Try the sample](examples/README.md) · [Troubleshoot a run](docs/troubleshooting.md)

## Find the actions

After [registering the connector](docs/preview.md), start a workflow with a trigger such as **Recurrence** or **Request**. Select **Add an action**, search for `logicmail` and choose **Retrieve mailbox attachments** under **LogicMail**.

<img src="docs/images/search.png" width="704" alt="The LogicMail search result lists Retrieve mailbox attachments and Complete mailbox processing as built-in actions." />

| Action | When to use it | Microsoft Graph application permission |
| --- | --- | --- |
| [Retrieve mailbox attachments](#retrieve-mailbox-attachments) | Read matching files and get the IDs of the emails they came from. The mailbox stays unchanged. | [Mail.Read](https://learn.microsoft.com/graph/api/attachment-get) |
| [Complete mailbox processing](#complete-mailbox-processing) | After delivery, mark the emails as read, move them to another folder or do both. | [Mail.ReadWrite](https://learn.microsoft.com/graph/api/message-move) |

## Create a connection

Choose a connection name and configure the fields below. Reuse the same connection for both actions so they operate on the same mailbox.

| Name | Key | Required | Type | Default | Description |
| --- | --- | --- | --- | --- | --- |
| **Mailbox** | `mailbox` | Yes | string | — | User principal name (UPN) or directory object ID of the mailbox. |
| **Managed identity** | `managedIdentityResourceId` | No | string | System-assigned | Choose an identity attached to the logic app. For a user-assigned identity, the designer stores its full Azure resource ID. |
| **Maximum payload (MB)** | `maxPayloadMB` | No | integer | `50` | Total decoded file content per retrieval, from 1 to 50 decimal MB. |

Limit mailbox access using [Exchange Online application RBAC](https://learn.microsoft.com/exchange/permissions-exo/application-rbac). Check existing Microsoft Entra grants too. A broader grant can still permit access to other mailboxes. Sender and subject filters only select messages.

For file-based deployment, see [Configure connections.json](docs/preview.md#configure-connectionsjson).

## Build a workflow

Suppose five emails each contain four matching CSVs. **Attachments** gives you 20 files to deliver. **Message IDs for delivery** gives you five emails to update.

1. Add **Retrieve mailbox attachments**. Under **Allowed extensions**, enter `.csv`.
2. Add **For each** and select **Attachments** from Retrieve. Put the destination action inside the loop. For binary content, use `base64ToBinary(item()?['contentBytes'])` in the expression editor.
3. Add **Complete mailbox processing** **after** the loop. Set **Run after** to require the loop to succeed. In **Delivered message IDs**, select **Message IDs for delivery** once. Choose **Yes** for **Mark as read**.
4. Add a **Condition** on **All succeeded**. If it is false, use the per-message results to determine which updates need attention.

> [!IMPORTANT]
> Completion updates the entire email, including any attachments excluded by your filters. If an upload fails, leave the message eligible for another run. The [Mailbox to Blob sample](examples/README.md) shows how to stop after an upload failure and avoid marking those emails as read.

## Retrieve mailbox attachments

**Operation ID** `retrieveMailboxAttachments`

Reads the oldest messages first. Each email’s matching files stay together. The action skips embedded messages and reference attachments.

### Parameters

All retrieval parameters are optional. Under **Advanced parameters**, select **Show all** to see filters and size limits alongside the defaults shown below. In code view, use JSON booleans and numbers.

<img src="docs/images/defaultConnector.png" width="560" alt="Retrieve defaults to 25 messages per page, a scan limit of 100 messages, up to 100 files, ordered delivery and 10 requests per Graph batch." />

| Name | Key | Type | Default | Description |
| --- | --- | --- | --- | --- |
| **Folder ID** | `folderId` | string | `inbox` | Folder ID or [well-known folder name](https://learn.microsoft.com/graph/api/resources/mailfolder#well-known-folder-names). |
| **Unread only** | `unreadOnly` | boolean | `true` | Select unread messages. Retrieval leaves their read state unchanged. |
| **Exclude inline files** | `excludeInline` | boolean | `true` | Skip inline files such as signature images. |
| **Allowed extensions** | `allowedExtensions` | string[] | `[]` | Up to 100 case-insensitive suffixes, including the dot. For example, `[".csv", ".xlsx"]`. Omit the field or use `[]` for all filenames. The next release also accepts `["*"]` alone. |
| **From addresses** | `senders` | string[] | `[]` | Up to 100 exact From addresses. Case is ignored. |
| **Subject contains** | `subjectContains` | string | — | Case-insensitive literal substring, up to 256 characters. Spaces count, so `"Invoice "` matches `Invoice 42` and excludes `InvoiceSummary`. |
| **Messages per page** | `pageSize` | integer | `25` | 1–100 messages per Graph page. |
| **Maximum messages to scan** | `maxMessages` | integer | `100` | 1–500 messages per run, counted before local filters. |
| **Maximum files** | `maxAttachments` | integer | `100` | 1–500 matching files per run. |
| **Maximum file content per run (MB)** | `maxTotalSizeMB` | integer | Connection limit | 1 MB up to the connection limit. One MB is 1,000,000 bytes. |
| **Maximum file content per run (bytes)** | `maxTotalBytes` | integer | Connection limit | Use a byte count instead of `maxTotalSizeMB`. Set at most one size limit. |
| **Allow out-of-order delivery** | `allowOutOfOrder` | boolean | `false` | Allow later messages to pass one that cannot fit. |
| **Requests per Graph batch** | `batchSize` | integer | `10` | 1–20 requests per batch for metadata or file content. |

### Returns

| Name | Path | Type | Description |
| --- | --- | --- | --- |
| **Attachments** | `body.attachments` | object[] | One item per matching file. Each has `messageId`, `attachmentId`, `fileName`, `size` in bytes and Base64 `contentBytes`. |
| **Message IDs for delivery** | `body.messageIds` | string[] | Distinct IDs of emails with files in this result. Pass the array to Complete after successful delivery. |
| **Messages scanned** | `body.messagesScanned` | integer | Number of messages examined before local filtering. |
| **Total bytes** | `body.totalBytes` | integer | Actual decoded bytes returned. |
| **More mail beyond scan window** | `body.scanLimitReached` | boolean | More pages or messages were available when scanning stopped. |
| **Messages deferred by file or size limits** | `body.capacityReached` | boolean | At least one matching email could not fit. |
| **More mail to check** | `body.hasMoreMessages` | boolean | Either the scan limit or a capacity limit was reached. |
| **Deferred messages** | `body.deferredMessages` | object[] | Known deferrals with `messageId`, `attachmentCount`, estimated `totalBytes` and `reason`. |
| **Known deferred files** | `body.attachmentsDeferred` | integer | Matching files in the known deferred messages. |

[Code view and raw outputs](docs/reference.md#retrieve-mailbox-attachments) · [Ordering and capacity limits](docs/troubleshooting.md#messages-are-deferred)

## Complete mailbox processing

**Operation ID** `completeMailboxProcessing`

Updates the supplied messages in groups of up to 20. Select at least one operation. If you select both, LogicMail marks each email as read before attempting to move it.

### Parameters

In **Delivered message IDs**, select **Message IDs for delivery** from the dynamic content list. One selection passes the entire array. In the five-email example, setting **Mark as read** to **Yes** updates all five emails after the 20 uploads succeed.

<img src="docs/images/completeMailbox.png" width="560" alt="Complete mailbox processing with the Message IDs for delivery array in Delivered message IDs and Mark as read set to Yes." />

| Name | Key | Required | Type | Description |
| --- | --- | --- | --- | --- |
| **Delivered message IDs** | `messageIds` | Yes | string[] | Select **Message IDs for delivery** from Retrieve. Supply up to 500 IDs. Duplicate IDs count once after validation. An empty array makes no writes. |
| **Mark as read** | `markAsRead` | No | boolean | Set to `true` to mark each email as read. Defaults to `false`. |
| **Destination folder ID** | `destinationFolderId` | No | string | Move messages to a folder in the same mailbox. Use its ID or a well-known name such as `archive`. |

### Returns

| Name | Path | Type | Description |
| --- | --- | --- | --- |
| **All succeeded** | `body.allSucceeded` | boolean | True when every requested operation succeeded for every supplied message. |
| **Successful messages** | `body.successful` | integer | Number of distinct messages fully updated. |
| **Incomplete messages** | `body.failed` | integer | Number of messages with a failed, uncertain or unattempted update. |
| **Results** | `body.results` | object[] | Original and moved IDs, mark and move statuses, and available HTTP status codes. |

An action can return `OK` with `allSucceeded: false`. Check the result before retrying. A move can change the message ID.

[Code view and raw outputs](docs/reference.md#complete-mailbox-processing) · [Recover a partial update](docs/troubleshooting.md#some-mailbox-updates-are-incomplete)

## Compare Graph batches

Five test emails each contained four 1,000-byte CSV files. With all five emails on one page, a batch size of 20 reduced the HTTP request count from 26 to 3. Each run still performed 26 Graph operations.

![Retrieval at batch sizes 1, 10 and 20 took 4.8, 3.4 and 2.7 seconds respectively, using 26, 4 and 3 HTTP requests.](docs/images/graph-batching.png)

These are individual Azure measurements for **Retrieve mailbox attachments**. Timings vary with file size, paging and throttling. They exclude storage and mailbox updates. [See how to interpret the counters](docs/reference.md#graph-request-counts).

## Next steps

- [Build and deploy the preview](docs/preview.md)
- [Run the Mailbox to Blob example](examples/README.md)
- [Inspect action inputs and outputs](docs/reference.md)
- [Troubleshoot errors and repeat delivery](docs/troubleshooting.md)
