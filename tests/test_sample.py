"""Offline contract checks for the Standard mailbox-to-Blob workflow."""
import json
from pathlib import Path
import unittest


APP = Path(__file__).resolve().parents[1] / "examples" / "LogicApp"


def load(path):
    return json.loads((APP / path).read_text(encoding="utf-8"))


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.settings = load("local.settings.example.json")["Values"]
        cls.connections = load("connections.json")["serviceProviderConnections"]
        cls.flow = load("MailboxToBlob/workflow.json")["definition"]
        cls.actions = cls.flow["actions"]
        cls.guard = cls.actions["Upload_all"]["actions"]["Continue_uploading"]
        cls.upload = cls.guard["actions"]["Upload_blob"]
        cls.gate = cls.actions["Completion_enabled"]
        cls.complete = cls.gate["actions"]["Complete"]

    def test_bindings_and_run_history(self):
        for action, connection, operation in (
            (self.actions["Retrieve"], "logicMail", "retrieveMailboxAttachments"),
            (self.upload, "AzureBlob", "uploadBlob"),
            (self.complete, "logicMail", "completeMailboxProcessing"),
        ):
            with self.subTest(operation=operation):
                self.assertEqual(action["type"], "ServiceProvider")
                self.assertEqual(action["inputs"]["serviceProviderConfiguration"], {
                    "connectionName": connection,
                    "operationId": operation,
                    "serviceProviderId": "/serviceProviders/" + connection,
                })
                self.assertEqual(self.connections[connection]["serviceProvider"]["id"],
                                 "/serviceProviders/" + connection)
                self.assertCountEqual(action["runtimeConfiguration"]["secureData"]["properties"],
                                      ["inputs", "outputs"])
        for name, connection in self.connections.items():
            for key, value in connection["parameterValues"].items():
                if (name, key) == ("logicMail", "maxPayloadMB"):
                    continue
                self.assertIn(value, {f"@appsetting('{key}')" for key in self.settings})

    def test_capacity_does_not_block_delivery(self):
        ceiling = self.connections["logicMail"]["parameterValues"]["maxPayloadMB"]
        self.assertEqual(ceiling, 50)
        params = self.actions["Retrieve"]["inputs"]["parameters"]
        self.assertEqual(params["maxTotalSizeMB"], 25)
        self.assertLessEqual(params["maxTotalSizeMB"], ceiling)
        self.assertNotIn("maxTotalBytes", params)
        self.assertEqual(params["pageSize"], 25)
        self.assertEqual(params["maxMessages"], 100)
        self.assertEqual(params["maxAttachments"], 100)
        self.assertEqual(params["batchSize"], 10)
        self.assertIs(params["unreadOnly"], True)
        self.assertNotIn("capacityReached", self.gate["expression"])
        self.assertNotIn("hasMoreMessages", self.gate["expression"])
        self.assertNotIn("deferredMessages", json.dumps(self.complete))

    def test_oldest_first_serial_binary_transfer(self):
        self.assertIs(self.actions["Retrieve"]["inputs"]["parameters"]["allowOutOfOrder"], False)
        trigger = self.flow["triggers"]["manual"]
        self.assertEqual(trigger["runtimeConfiguration"]["concurrency"]["runs"], 1)
        loop = self.actions["Upload_all"]
        self.assertEqual(loop["foreach"], "@body('Retrieve')['attachments']")
        self.assertEqual(loop["runtimeConfiguration"]["concurrency"]["repetitions"], 1)
        self.assertEqual(loop["runAfter"], {"Initialize_upload_failure": ["Succeeded"]})
        params = self.upload["inputs"]["parameters"]
        self.assertEqual(params["content"], "@base64ToBinary(item()['contentBytes'])")
        self.assertIn("item()['messageId']", params["blobName"])
        self.assertIn("item()['attachmentId']", params["blobName"])
        self.assertNotIn("fileName", params["blobName"])
        self.assertEqual(self.actions["Retrieve"]["inputs"]["parameters"]["allowedExtensions"], [".csv"])

    def test_upload_failure_skips_remaining_writes_and_fails_run(self):
        init = self.actions["Initialize_upload_failure"]
        self.assertEqual(init["type"], "InitializeVariable")
        self.assertEqual(init["runAfter"], {"Retrieve": ["Succeeded"]})
        self.assertEqual(init["inputs"]["variables"],
                         [{"name": "uploadFailed", "type": "boolean", "value": False}])
        self.assertEqual(set(self.actions["Upload_all"]["actions"]), {"Continue_uploading"})
        self.assertEqual(self.guard["type"], "If")
        self.assertEqual(self.guard["expression"], "@equals(variables('uploadFailed'), false)")
        self.assertEqual(self.guard["else"]["actions"], {})
        record = self.guard["actions"]["Record_upload_failure"]
        self.assertEqual(record["type"], "SetVariable")
        self.assertEqual(record["runAfter"], {"Upload_blob": ["Failed", "TimedOut"]})
        self.assertEqual(record["inputs"], {"name": "uploadFailed", "value": True})
        check = self.actions["Check_uploads"]
        self.assertEqual(check["type"], "If")
        self.assertEqual(check["runAfter"], {"Upload_all": ["Succeeded", "Failed", "TimedOut"]})
        self.assertEqual(check["expression"],
                         "@or(variables('uploadFailed'), not(equals(actions('Upload_all')['status'], 'Succeeded')))")
        fail = check["actions"]["Report_upload_failure"]
        self.assertEqual(fail["type"], "Terminate")
        self.assertEqual(fail["inputs"]["runStatus"], "Failed")
        self.assertEqual(fail["runAfter"], {})
        self.assertEqual(check["else"]["actions"], {})

    def test_opt_in_only_after_all_uploads(self):
        self.assertNotIn("triggerBody", json.dumps(self.actions))
        self.assertEqual(self.settings["LogicMail_EnableCompletion"], "false")
        self.assertEqual(self.gate["runAfter"], {"Check_uploads": ["Succeeded"]})
        self.assertIn("equals(appsetting('LogicMail_EnableCompletion'), 'true')", self.gate["expression"])
        self.assertIn("greater(length(body('Retrieve')['messageIds']), 0)", self.gate["expression"])
        self.assertEqual(self.complete["inputs"]["parameters"],
                         {"messageIds": "@body('Retrieve')['messageIds']", "markAsRead": True})
        self.assertEqual(self.complete["inputs"]["retryPolicy"], {"type": "none"})
        check = self.gate["actions"]["Check_completion"]
        self.assertEqual(check["runAfter"], {"Complete": ["Succeeded"]})
        self.assertEqual(check["expression"], "@equals(body('Complete')['allSucceeded'], true)")
        fail = check["else"]["actions"]["Report_partial_failure"]
        self.assertEqual(fail["type"], "Terminate")
        self.assertEqual(fail["inputs"]["runStatus"], "Failed")


if __name__ == "__main__":
    unittest.main()
