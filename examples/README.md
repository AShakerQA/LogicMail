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
   mailbox. For a user-assigned identity, attach it to the app and choose
   its name in the **Managed identity** dropdown. For a file-based deployment,
   set `managedIdentityResourceId` to its full ARM resource ID alongside
   `mailbox` in [connections.json](LogicApp/connections.json).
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

## Test deferral across two runs

The sample sets `maxTotalSizeMB` to 25 MB of decoded attachments per run.
Omit that action parameter to inherit the connection's `maxPayloadMB` limit
(50 MB by default). Each run scans up to 100 messages in pages of 25 and
accepts at most 100 files. Graph batches hold up to ten requests. One MB
means 1,000,000 bytes.

The default `allowOutOfOrder: false` processes eligible messages oldest first.
Retrieval stops at the first message whose matching attachments cannot all
fit in the remaining space or file count. The workflow uploads the returned
files one at a time. Set `allowOutOfOrder` to `true` only if later messages may
use leftover capacity ahead of earlier ones.

1. In an isolated test copy, set the Retrieve action's `maxTotalSizeMB` to
   `1` and enable acknowledgement as above. Start with an empty inbox and
   empty destination. Send two unread emails with **two 300,000-byte CSVs
   each**. Give each file distinct contents and use different receipt times
   for the emails. Both emails fit individually.
2. Trigger once and wait for the workflow to finish. Expect two blobs from
   the older email. It should be read and the newer one unread. The remaining
   400,000 bytes could hold another file, but LogicMail keeps the matching
   files of each message together. Only delivered message IDs reach Complete.
3. Trigger again. Expect four blobs and two read emails. A third run should
   have no new uploads. With completion disabled, the same unread mail
   remains eligible instead. Keep the inbox unchanged between test runs.
4. With the 1 MB limit still in place, send an email with two 600,000-byte
   CSVs. After it arrives, send a later one with one 100,000-byte CSV. Under
   the default ordering both should stay unread and no new blobs should
   appear. Increase the action limit to 2 MB and run again to deliver both.
   To test the alternative, repeat with fresh messages at 1 MB and set
   `allowOutOfOrder` to `true`. Only the small CSV should be copied. Restore
   the original settings and permissions afterwards.

## Polling and recovery

To poll automatically, replace the manual trigger in a test copy with
**Recurrence**. Keep both trigger concurrency and loop parallelism at one,
as in the sample, so runs and individual uploads cannot overlap.
Use a dedicated folder with one consumer. Each run queries the folder
again. Progress depends on successful acknowledgement removing delivered
messages from the unread selection. There is no saved cursor.

Monitor counts such as `attachmentsDeferred` and the `capacityReached` and
`hasMoreMessages` flags without logging attachment data or message IDs.
When a message exceeds the full byte or file allowance, retries alone cannot
resolve it. Under the default ordering it also holds up all later messages.
Adjust the limits or route that message separately. A full scan
window of oversized or unmatched mail can hide later items. Check that folder
if several runs report more results without making progress.

If an upload fails or times out, the workflow skips all later uploads,
fails the run and leaves **all messages in that run** unread. Existing
writes stay in storage. Retries can create new blob versions and repeat
downstream notifications. Message updates can succeed
individually even if the workflow fails. Check the mailbox and destination
before recovery. For moves, reconcile ambiguous results before retrying
because a move can change the message ID.

Service provider inputs and outputs are masked in run history. Restrict
access to the stateful app, history and storage as well. Use synthetic data
until you have verified the host's secure-data behaviour and retry settings.

[Built-in Azure Blob upload parameters](https://learn.microsoft.com/azure/logic-apps/connectors/built-in/reference/azureblob/#upload-blob-to-storage-container)
