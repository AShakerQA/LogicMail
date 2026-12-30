"""Build an isolated sample from the local NuGet package and check runtime registration."""
from pathlib import Path
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
ID = "LogicMail.Extensions"
VERSION = "0.1.0-preview.1"
APP = ROOT / "examples/LogicApp"
FEED = ROOT / "artifacts/feed"


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def verify():
    package = FEED / f"{ID}.{VERSION}.nupkg"
    with ZipFile(package) as archive:
        files = set(archive.namelist())
        dll = f"lib/net8.0/{ID}.dll"
        require({"README.md", "LICENSE", "logicmail.png", dll} <= files, "Missing package files")
        require([x for x in files if x.startswith("lib/")] == [dll], "Unexpected assemblies")
        require(not any(x.endswith((".json", ".cs", ".pfx", ".pem")) for x in files), "Unexpected content")
        manifest = ET.fromstring(archive.read(ID + ".nuspec"))
        require(manifest.findtext(".//{*}version") == VERSION and manifest.findtext(".//{*}id") == ID,
                "Unexpected package identity")
        digest = hashlib.sha256(archive.read(dll)).digest()

    # Isolate package resolution so an earlier preview cannot mask a broken candidate.
    with tempfile.TemporaryDirectory(dir=FEED.parent) as tmp:
        work = Path(tmp)
        sample = work / "consumer"
        shutil.copytree(APP, sample, ignore=shutil.ignore_patterns("bin", "obj", "local.settings.json"))
        project = ET.parse(sample / "LogicApp.csproj")
        ref = project.find(".//ProjectReference")
        ref.tag = "PackageReference"
        ref.attrib = {"Include": ID, "Version": f"[{VERSION}]"}
        project.write(sample / "LogicApp.csproj")
        config = work / "NuGet.Config"
        config.write_text("""<configuration>
  <packageSources>
    <clear />
    <add key="local" value="../feed" />
    <add key="public" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="LogicMail.Extensions" /></packageSource>
    <packageSource key="public"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>""", encoding="utf-8")
        env = dict(os.environ, NUGET_PACKAGES=str(work / "cache"))
        subprocess.run(["dotnet", "restore", "--configfile", str(config)], env=env, cwd=sample, check=True)
        subprocess.run(["dotnet", "build", "--no-restore", "-c", "Release"], env=env, cwd=sample, check=True)
        output = sample / "bin/Release/net10.0/bin"
        installed = (output / (ID + ".dll")).read_bytes()
        require(hashlib.sha256(installed).digest() == digest, "Wrong consumer DLL")
        metadata = json.loads((output / "extensions.json").read_text(encoding="utf-8-sig"))
        entries = [item for item in metadata["extensions"]
                   if item["typeName"].startswith(ID + ".LogicMailStartup,")]
        require(len(entries) == 1, "Expected one LogicMail startup registration")
        (FEED / (ID + ".dll")).write_bytes(installed)
    print("Verified preview package, installed DLL and startup metadata.")


if __name__ == "__main__":
    verify()
