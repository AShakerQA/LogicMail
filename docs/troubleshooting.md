# Troubleshoot a LogicMail run

[LogicMail](../README.md) · [Install the preview](preview.md) · [Action examples](reference.md)

Check the action that stopped first. A successful **Retrieve mailbox attachments** leaves the mailbox unchanged. A successful **Complete mailbox processing** can still contain incomplete message updates. Keep attachment bytes, IDs, paging URLs and tokens out of logs and support requests.

## No files arrived

1. Check **Messages scanned** and the mailbox, folder and identity on the connection. With **Unread only** enabled, opening a test message in a mail client can change eligibility.
2. Check **From addresses**, **Subject contains** and **Allowed extensions**. The subject filter searches for literal text, including boundary spaces. Enter `.csv` with the dot. Inline files are excluded by default.
3. Check **Messages deferred by file or size limits** and **More mail beyond scan window**. Each run starts at the beginning of the folder. An entire window of unmatched emails can hide later mail. Narrow the folder contents or adjust **Maximum messages to scan**.
4. If Retrieve returned files, inspect the destination and loop separately. Confirm that the loop uses **Attachments** and that binary destinations decode `contentBytes` once.

Do not loop solely on `hasMoreMessages`. Repeated scans can return the same messages indefinitely when nothing changes in the folder.

## Messages are deferred

LogicMail sorts by `receivedDateTime` ascending. Graph determines the order of ties. Matching files from one email stay together. A group that fits exactly is accepted.

| Reason in `deferredMessages` | Meaning | Action |
| --- | --- | --- |
| `ByteLimit` | The remaining space is too small for this group. | Complete earlier deliveries and try a fresh run. |
| `AttachmentLimit` | The group exceeds the remaining file count. | Complete earlier deliveries and try a fresh run. |
| `MessageTooLarge` | This email exceeds the entire byte allowance. | Raise the limit within the connection ceiling or handle the email separately. |
| `TooManyAttachments` | This email exceeds the entire file allowance. | Raise **Maximum files** up to 500 or handle the email separately. |

For a 25 MB limit, consider three messages with estimated sizes of 15, 12 and 4 MB in receipt order. Assume all returned files are delivered and their emails marked as read before the next unread-only run.

| Allow out-of-order delivery | First run | Second run |
| --- | --- | --- |
| No (default) | 15 MB | 12 MB, then 4 MB |
| Yes | 15 MB, then 4 MB | 12 MB |

Ordered selection stops at the first deferral. The counts cover only known deferrals. An email larger than the entire allowance can block later mail until you intervene.

### File sizes and memory

Graph’s [attachment size estimate](https://learn.microsoft.com/office/client-developer/outlook/mapi/pidtagattachsize-canonical-property) can include property overhead. LogicMail reserves the estimate before downloading. A message close to the limit may be deferred even when the file contents alone would fit. Deferred totals use estimates. Returned `size` and the top-level `totalBytes` count decoded bytes.

Small files share batches with up to 2,000,000 bytes of reserved file content. Larger files use individual [raw downloads](https://learn.microsoft.com/graph/api/attachment-get) through `/$value`. Graph JSON responses are limited to 16 MiB each. The action buffers Base64 content in memory, adding about a third to the raw size before metadata. Lower the limit if your host or destination needs more headroom.

## Files arrive more than once

Each retrieval starts a new scan. The connector has no persistent cursor. Use a dedicated folder, one consumer and stable destination keys. For ordered transfers, set workflow concurrency and loop parallelism to one. Keep **Unread only** enabled and mark delivered emails as read or move them out of the source folder.

If an upload fails, skip Complete for that delivery. A retry can repeat prior successful uploads. An overwrite may still create another blob version or trigger another downstream event. Verify the destination’s behaviour before relying on it.

## Some mailbox updates are incomplete

Check `body.allSucceeded`, then inspect `body.results` for each original `messageId`. A requested mark runs before the move. A failed move can leave an email marked as read in its original folder. An unread-only poll will miss that email.

| `markStatus` or `moveStatus` | What to do |
| --- | --- |
| `Succeeded` | Keep the result. Use `movedMessageId` after a confirmed move. |
| `Failed` | Review `markHttpStatus` or `moveHttpStatus` and correct the cause before retrying. |
| `Unknown` | Check mailbox state first. Graph may have applied the write. |
| `NotAttempted` | Check earlier batches and the identity. A token failure before sending leaves the affected writes unattempted. |
| `NotRequested` | This operation was disabled. No action is needed. |

Set the completion action’s retry policy to **None**. Reconcile uncertain changes before retrying only outstanding work. A [move](https://learn.microsoft.com/graph/api/message-move) can change the message ID. Delivery and mailbox changes are separate operations.

## Action errors

In run history, open the failed action and select **Show raw outputs**. For a status such as `BadGateway`, check `body.error.code` and, when present, `body.error.reason` to identify the cause.

<img src="images/badGateway.png" width="540" alt="A failed action shows BadGateway on the Parameters tab. Show raw outputs is next to Outputs." />

For example, if LogicMail rejects a Graph next-page link, the response includes `InvalidPageLink`.

```json
{
  "statusCode": "BadGateway",
  "body": {
    "error": {
      "code": "InvalidGraphResponse",
      "message": "LogicMail rejected a Graph next-page link. Check the mailbox and collection path.",
      "reason": "InvalidPageLink"
    }
  }
}
```

| Error code | What to check |
| --- | --- |
| `InvalidConnection` | Mailbox UPN or object ID, legacy client GUID and payload ceiling of 1–50 MB. |
| `InvalidManagedIdentity` | Use one valid identity selector. Omit both fields for the system-assigned identity. |
| `InvalidInput` | Check spelling, JSON types and bounds. Omit unused fields, supply only one size limit and pass a flat array of IDs to Complete. |
| `IdentityUnavailable` | Check the selected identity’s assignment and token acquisition on the host. |
| `GraphRequestFailed` | Check the HTTP status, application permission, mailbox scope and folder. |
| `GraphReadFailed` | A batched read failed. Check the identity for 401, mailbox permissions for 403 and throttling for 429. Other member errors return 502. |
| `InvalidGraphResponse` | A repeated or invalid next-page link can cause `InvalidPageLink`. Verify the provider version, mailbox and folder. Otherwise check attachment metadata and content validation. |
| `LimitExceeded` or `ResponseTooLarge` | Reduce page or batch size for large responses. Investigate messages with unusually many attachment pages. |
| `GraphUnavailable` or `CancelledOrTimedOut` | Check connectivity, throttling and run size. Each action has a 90-second cancellation budget. Reconcile writes first. |
| `OperationNotSupported` | Verify the operation ID in code view. |
| `InternalError` | Record the connector version, action name and run time. Reproduce with synthetic mail. |

For HTTP 429, LogicMail retries up to twice at the HTTP level and twice for individual throttled batch members, within the action budget. If throttling persists, Complete preserves known outcomes and stops before further writes. A successful mark can therefore have a move status of `NotAttempted`. Reduce overlapping runs and follow [Microsoft Graph throttling guidance](https://learn.microsoft.com/graph/throttling).
