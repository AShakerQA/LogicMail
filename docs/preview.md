# Install the LogicMail preview

[LogicMail](../README.md) · [Action reference](reference.md) · [Troubleshooting](troubleshooting.md)

LogicMail is an action-only extension for Azure Logic Apps **Standard**. It runs inside the workflow host and calls the public Microsoft Graph v1.0 endpoint. Your workflow supplies the trigger, destination and delivery policy.

## Choose an installation

| Starting point | What to use |
| --- | --- |
| New test app | Build the [sample project](../examples/LogicApp/LogicApp.csproj). It references the extension directly. |
| Existing SDK-based Standard app | Use the `LogicMail.Extensions.0.1.0-preview.1.nupkg` package with its dependencies and generated startup registration. |
| Existing compatible preview installation | Update the registered extension through your deployment process. Confirm that the host already supplies the required dependencies. |

A successful [Preview workflow](https://github.com/AShakerQA/LogicMail/actions/workflows/preview.yml) produces a **LogicMail-preview** artifact containing the package and verified DLL. Choose the run for the commit you intend to deploy. The workflow does not publish to NuGet or deploy to Azure.

## Build and verify

Use the .NET 10 SDK selected by [global.json](../global.json) and Python 3. The extension targets .NET 8. The test runner and sample target .NET 10. Allow several gigabytes for the initial Workflows SDK restore.

Run these commands from the repository root.

```sh
dotnet test LogicMail.sln -c Release
python3 tests/test_sample.py
dotnet build examples/LogicApp -c Release
dotnet pack src/LogicMail.Extensions -c Release -o artifacts/feed
python3 scripts/check_preview.py
dotnet list src/LogicMail.Extensions package --vulnerable --include-transitive
```

The [verification script](../scripts/check_preview.py) restores the exact package into a temporary sample with a fresh package cache, compares the installed DLL hash and checks for one `LogicMailStartup` entry in `bin/extensions.json`. It writes the verified `LogicMail.Extensions.dll` to `artifacts/feed`. These checks use no mailbox credentials.

Review restore and build warnings. Known SDK warnings include `NETSDK1188` for ICU locales and `MSB3246` for `sentsepall.dll`. Check that the provider loads on the intended host.

## Register the connector

For a package-based project, configure `artifacts/feed` as a local NuGet source. Replace the sample’s project reference with the following entry in an `ItemGroup`. Keep the Workflows SDK reference.

```xml
<PackageReference Include="LogicMail.Extensions" Version="[0.1.0-preview.1]" />
```

Build and deploy the complete Standard application, including the generated registration metadata and dependencies. Confirm the deployed `bin/extensions.json` contains one startup entry for `LogicMail.Extensions.LogicMailStartup`. A DLL copied into an unregistered app cannot register itself.

When updating an existing preview, retain the previous build for rollback. Rebuild from the intended package even if its preview version is unchanged. Use an isolated package cache to avoid reusing an older binary with the same version. Restart the host after updating the deployment and reopen the designer. If a previous connection saved one `AdditionalParameters` field, recreate it using the individual fields.

## Grant mailbox access

1. Choose a dedicated test mailbox. Enable the system-assigned identity or attach a user-assigned identity to the logic app.
2. Grant the identity [Mail.Read](https://learn.microsoft.com/graph/api/attachment-get) for retrieval. Grant [Mail.ReadWrite](https://learn.microsoft.com/graph/api/message-update) only when you need to mark or move messages.
3. Restrict access to the intended mailbox using [Exchange Online application RBAC](https://learn.microsoft.com/exchange/permissions-exo/application-rbac). Review existing Microsoft Entra application permissions, which can grant broader access independently.
4. Under **Built-in**, select **LogicMail** and **Retrieve mailbox attachments**. Choose a connection name and verify the selected identity before saving. If the expected identity is missing, check its assignment to the app and reopen the designer.

## Configure connections.json

The following example uses the system-assigned identity. Set `LogicMail_Mailbox` to the mailbox UPN or directory object ID in the app settings. For an existing app, merge only the `logicMail` entry under `serviceProviderConnections`. Preserve other connections and settings.

```json
{
  "serviceProviderConnections": {
    "logicMail": {
      "displayName": "Test mailbox",
      "parameterSetName": "connectionString",
      "parameterValues": {
        "mailbox": "@appsetting('LogicMail_Mailbox')",
        "maxPayloadMB": 50
      },
      "serviceProvider": { "id": "/serviceProviders/logicMail" }
    }
  },
  "managedApiConnections": {}
}
```

| Property | Purpose |
| --- | --- |
| `logicMail` | Use this connection key as `connectionName` in both actions. |
| `parameterSetName` | The provider uses `connectionString` as the parameter set name. Authentication uses managed identity. |
| `mailbox` | Mailbox UPN or directory object ID. |
| `maxPayloadMB` | Optional ceiling from 1 to 50 decimal MB. An integer or string of digits is accepted for this connection setting. |
| `serviceProvider.id` | The registered provider ID is `/serviceProviders/logicMail`. |

For a **user-assigned identity**, set `managedIdentityResourceId` inside `parameterValues`. Use the full Azure resource ID of the identity attached to the app. Replace the example values before deploying.

```json
{
  "mailbox": "@appsetting('LogicMail_Mailbox')",
  "managedIdentityResourceId": "/subscriptions/12345678-1111-2222-3333-123456789abc/resourceGroups/example/providers/Microsoft.ManagedIdentity/userAssignedIdentities/mail-reader",
  "maxPayloadMB": 50
}
```

Earlier deployments can still supply `managedIdentityClientId` as a client GUID. Supply only one identity field. For the system-assigned identity omit both fields entirely. The connector rejects an invalid selection before sending a Graph request.

## Verify the deployment

Start with one synthetic unread email and one small CSV. Run Retrieve with **Allowed extensions** set to `.csv`. Expect one file, one message ID and an unchanged email. Secure the action’s inputs and outputs and restrict access to run history before handling real mail.

Next, try the [Mailbox to Blob sample](../examples/README.md) in an isolated app. Its destination writes are enabled on invocation. Mailbox updates are disabled by default.
