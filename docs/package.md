# LogicMail.Extensions

Use a managed identity to retrieve email attachments in **Azure Logic Apps Standard** and update the source emails after delivery. The extension targets .NET 8 and uses Microsoft Graph v1.0.

[Connector reference](https://github.com/AShakerQA/LogicMail#logicmail) · [Installation](https://github.com/AShakerQA/LogicMail/blob/main/docs/preview.md) · [Sample workflow](https://github.com/AShakerQA/LogicMail/tree/main/examples)

## Set up the connector

Reference the package in a compatible Workflows SDK project. Build and deploy the Standard app with its dependencies and generated startup registration. Verify that **LogicMail** appears under **Built-in** in the designer.

Create a connection with the mailbox UPN or directory object ID and a managed identity attached to the app. Scope access to the intended mailbox using [Exchange Online application RBAC](https://learn.microsoft.com/exchange/permissions-exo/application-rbac).

| Action | Operation ID | Required Graph access |
| --- | --- | --- |
| Retrieve mailbox attachments | `retrieveMailboxAttachments` | `Mail.Read` |
| Complete mailbox processing | `completeMailboxProcessing` | `Mail.ReadWrite` |

## Deliver the files

1. Add **Retrieve mailbox attachments**. By default, it reads unread emails in the inbox and skips inline files. Select **Allowed extensions** to filter files.
2. Select **Attachments** as the input to **For each**. Pass `base64ToBinary(item()?['contentBytes'])` to a binary destination inside the loop. Choose destination keys that handle repeated delivery.
3. After all required writes succeed, optionally add **Complete mailbox processing**. Set **Delivered message IDs** to **Message IDs for delivery** once, outside the loop. Choose **Mark as read**, a destination folder or both.
4. Check **All succeeded**. An email can be marked as read even if a subsequent move fails. Check the mailbox before retrying uncertain writes.

The connection allows up to 50 decimal MB of decoded files per retrieval. The action keeps matching files from the same email together. Review deferred messages when a run reaches its limits. Protect file content, identifiers and run history.

[Action examples](https://github.com/AShakerQA/LogicMail/blob/main/docs/reference.md) · [Troubleshooting](https://github.com/AShakerQA/LogicMail/blob/main/docs/troubleshooting.md)
