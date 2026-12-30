# Mailbox to Blob

[MailboxToBlob](LogicApp/MailboxToBlob/workflow.json) is a manually triggered,
stateful Standard workflow. It copies unread, non-inline CSV attachments from one
test inbox into a dedicated Blob container. Mailbox updates default to off.
The sample uses the extension through a project reference.

## Check the wiring offline

Run these commands from the repository root with Python 3 and .NET 10.

```sh
python3 tests/test_sample.py
dotnet build examples/LogicApp -c Release
```

The Python checks inspect the JSON bindings, transfer mapping and completion
guard. Neither command runs the workflow. The build needs NuGet access on a
cold cache. Local settings contain placeholders. Azurite can emulate Storage,
but it does not provide a managed identity or emulate Graph.

## Try it in an isolated Standard app

1. Use a dedicated dev mailbox and an empty private container named
   `logicmail-preview`. Keep the app's runtime storage separate. An invocation
   **writes blobs** even when completion is disabled. Avoid real mail and
   production credentials.
2. Give the app's system-assigned managed identity read access to just the test
   mailbox. For a user-assigned identity, attach it to the app and add its
   client ID as `managedIdentityClientId` alongside `mailbox` in
   [connections.json](LogicApp/connections.json).
3. Set `LogicMail_Mailbox` to the test UPN, `LogicMail_BlobConnection` to a
   protected connection string for the test account and
   `LogicMail_EnableCompletion` to `false`. Use a Key Vault reference for
   the connection string. Keep credentials out of source control. To use
   identity-based Blob access, generate a built-in Azure Blob connection in
   the designer and use its connection entry under the name `AzureBlob`.
4. Deploy the built Standard sample with its startup registration. Protect
   the request endpoint and keep the signed callback URL private. Send a
   test email containing two small CSV files with the same name and a PDF.
   POST `{}` to the trigger. The payload cannot select the mailbox or enable
   writes to it. Check run history for completion after trigger acceptance.
5. Expect two distinct blobs with the CSV bytes and an unread email. A repeat
   run should overwrite the same two names. The sample decodes each Base64
   value once and uses URL-safe encodings of the message and attachment IDs
   in the path. This avoids trusting filenames. IDs are reversible. Protect
   paths and use a separate container for each mailbox.
6. To test acknowledgement, grant scoped write access to the test mailbox
   and set `LogicMail_EnableCompletion` to `true`. An upload failure must
   leave the mail unread. After every upload succeeds, the workflow marks
   only the returned matching messages as read. This includes a message with
   both CSV and PDF files, even though only the CSVs were copied. It never
   moves messages. Restore the setting and permissions after testing.

## Operational limits

Each run scans up to ten messages and accepts at most 20 matching attachments
and 2 MiB total. Check the retrieval limits before adopting the sample. A
bounded scan can leave later mail unseen, particularly when the first messages
only contain nonmatching attachments or completion is off. This sample does
not advance a durable cursor.

Trigger runs and uploads are serial. A failed upload prevents completion for
the **entire run**. Existing writes stay in storage. Retries can create new blob
versions and repeat downstream notifications. Message updates can succeed
individually even if the workflow fails. Check the mailbox and destination
before recovery. For moves, reconcile ambiguous results before retrying
because a move can change the message ID.

Service provider inputs and outputs are masked in run history. Restrict
access to the stateful app, history and storage as well. Use synthetic data
until you have verified the host's secure-data behaviour and retry settings.

[Built-in Azure Blob upload parameters](https://learn.microsoft.com/azure/logic-apps/connectors/built-in/reference/azureblob/#upload-blob-to-storage-container)
