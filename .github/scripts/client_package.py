"""Pack, inspect and consume FileSentry.Client. No publishing credentials needed."""

import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

PACKAGE = "FileSentry.Client"
PROJECT = Path("src") / PACKAGE
SEARCH = "https://azuresearch-usnc.nuget.org/query?q=packageid%3AFileSentry.Client&prerelease=true&semVerLevel=2.0.0"
INDEX = "https://api.nuget.org/v3-flatcontainer/filesentry.client/index.json"


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def check_version(version, tag):
    number = r"(?:0|[1-9][0-9]*)"
    require(re.fullmatch(rf"{number}\.{number}\.{number}-preview\.[1-9][0-9]*", version),
            "Expected a numeric preview version such as 1.1.0-preview.1.")
    require(tag == f"client-v{version}", "Client tag does not match the project version.")


def fetch(url):
    try:
        with urllib.request.urlopen(url, timeout=20) as response:
            require(response.status == 200 and response.url == url, "Unexpected NuGet response.")
            payload = json.load(response)
            require(isinstance(payload, dict), "NuGet lookup failed: unexpected JSON.")
            return payload
    except urllib.error.HTTPError as error:
        if url == INDEX and error.url == INDEX and error.code == 404:
            return None
        raise


def check_id(version, owner):
    # Search contains owners but omits unlisted versions. Only the flat container
    # covers those. Never infer availability from an empty search alone.
    try:
        search = fetch(SEARCH)
        index = fetch(INDEX)
        hits, data = search["totalHits"], search["data"]
        require(type(hits) is int, "NuGet lookup failed: invalid hit count.")
        if hits == 0 and data == [] and index is None:
            print(f"{PACKAGE} appears free on nuget.org.", flush=True)
            return
        versions = index["versions"] if index is not None else []
        require(isinstance(versions, list) and all(isinstance(v, str) and v for v in versions),
                "NuGet lookup failed: invalid version list.")
        if version.lower() in {v.lower() for v in versions}:
            # A pull request cannot publish, and not every change needs a new version.
            require(os.getenv("GITHUB_EVENT_NAME") == "pull_request",
                    f"{PACKAGE} {version} already exists. Never reuse a version.")
            print(f"::notice::{PACKAGE} {version} is already published. "
                  "Change the version before the next release.", flush=True)
        require(hits == 1 and isinstance(data, list) and len(data) == 1
                and data[0]["id"].lower() == PACKAGE.lower(), "NuGet lookup failed: cannot confirm ownership.")
        owners = data[0]["owners"]
        if isinstance(owners, str):
            owners = [owners]
        require(isinstance(owners, list) and owners and all(isinstance(o, str) and o.strip() for o in owners),
                "NuGet lookup failed: missing owners.")
        require(owner, "ID is taken. Set NUGET_USER to the expected NuGet profile name.")
        require(owner.lower() in {o.lower() for o in owners},
                "ID belongs to another owner. Stop and consult the maintainer.")
        require(versions, "NuGet lookup failed: no version index for an existing ID.")
        print(f"{PACKAGE} belongs to the expected owner.", flush=True)
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        raise SystemExit(f"NuGet lookup failed ({type(error).__name__}).") from error


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def verify_files(directory, version, package_hash, symbols_hash):
    package = directory / f"{PACKAGE}.{version}.nupkg"
    symbols = package.with_suffix(".snupkg")
    require(set(directory.iterdir()) == {package, symbols}, "Unexpected or missing package files.")
    for path, digest in [(package, package_hash), (symbols, symbols_hash)]:
        require(not path.is_symlink() and sha256(path) == digest, f"SHA-256 mismatch for {path.name}.")
    return package


def inspect(package, version, commit):
    with zipfile.ZipFile(package) as archive:
        metadata = ET.fromstring(archive.read(f"{PACKAGE}.nuspec")).find("{*}metadata")
        for field, expected in {"id": PACKAGE, "version": version, "license": "MIT", "readme": "README.md"}.items():
            require(metadata.findtext("{*}" + field) == expected, f"Incorrect {field} in package.")
        require(metadata.find("{*}repository").get("commit") == commit, "Wrong repository commit.")
        require(metadata.find(".//{*}dependency") is None, "Unexpected client dependencies.")
        require(archive.read("README.md") == (PROJECT / "README.md").read_bytes(), "Wrong README.")
        for suffix in ("dll", "xml"):
            require(archive.read(f"lib/net10.0/{PACKAGE}.{suffix}"), "Empty client assembly or XML documentation.")
    with zipfile.ZipFile(package.with_suffix(".snupkg")) as archive:
        pdb = archive.read(f"lib/net10.0/{PACKAGE}.pdb")
        url = f"https://raw.githubusercontent.com/keremy321/FileSentry/{commit}/*"
        require(pdb.startswith(b"BSJB") and url.encode() in pdb, "Missing portable symbols or Source Link.")


def pack(directory, version):
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    require(commit == os.getenv("GITHUB_SHA", commit), "Wrong checkout.")
    timestamp = subprocess.check_output(["git", "show", "-s", "--format=%ct", "HEAD"], text=True).strip()
    directory.mkdir()
    subprocess.run(["dotnet", "pack", PROJECT, "-c", "Release", "-o", directory,
                    "-p:ContinuousIntegrationBuild=true", f"-p:DeterministicTimestamp={timestamp}"], check=True)
    package = directory / f"{PACKAGE}.{version}.nupkg"
    digest, symbols = sha256(package), sha256(package.with_suffix(".snupkg"))
    inspect(package, version, commit)
    verify_files(directory, version, digest, symbols)
    print(f"{package.name} SHA-256 {digest}\nSymbols SHA-256 {symbols}")
    with open(os.environ["GITHUB_OUTPUT"], "a") as output:
        print(f"package={digest}\nsymbols={symbols}", file=output)


def consume(package, version, digest):
    with tempfile.TemporaryDirectory() as temp:
        project = Path(temp).resolve()
        require(not project.is_relative_to(Path.cwd()), "Consumer must be outside the repository.")
        shutil.copy("global.json", project)
        cache = project / "cache"

        def dotnet(*args):
            subprocess.run(["dotnet", *args], cwd=project, check=True,
                           env={**os.environ, "NUGET_PACKAGES": str(cache)})

        dotnet("new", "console", "--name", "Consumer", "--output", ".", "--no-restore")
        dotnet("add", "package", PACKAGE, "--version", version, "--no-restore")
        dotnet("restore", "--source", package.parent, "--no-http-cache")
        installed = cache / PACKAGE.lower() / version / package.name.lower()
        require(sha256(installed) == digest, "Restored package SHA-256 mismatch.")
        (project / "Program.cs").write_text("""using FileSentry.Client;

using var client = new FileSentryClient(new FileSentryClientOptions
{
    BaseAddress = new Uri("https://example.invalid"),
    ApiKey = new string('x', 32)
});
IFileSentryClient files = client;
IFileSentryStorageClient storage = client;
await files.ListFilesAsync();
FileMetadataPage page = await storage.ListFilesPageAsync(10);
StorageUsage usage = await storage.GetStorageUsageAsync();
""")
        dotnet("build", "-c", "Release", "--no-restore", "-warnaserror")


def main(action, directory):
    version = ET.parse(PROJECT / f"{PACKAGE}.csproj").findtext("PropertyGroup/Version", "")
    tag = f"client-v{version}"
    if os.getenv("GITHUB_REF_TYPE") == "tag" or os.getenv("GITHUB_EVENT_NAME") == "push":
        tag = os.environ["GITHUB_REF_NAME"]
    check_version(version, tag)
    owner = os.getenv("NUGET_USER", "").strip()
    if action == "pack":
        check_id(version, owner)
        pack(directory, version)
    elif action in ("consume", "verify"):
        digest, symbols = os.environ["PACKAGE_SHA256"], os.environ["SYMBOLS_SHA256"]
        package = verify_files(directory, version, digest, symbols)
        if action == "consume":
            consume(package, version, digest)
        else:
            require(owner, "Set NUGET_USER before publishing.")
        check_id(version, owner)
        verify_files(directory, version, digest, symbols)
    else:
        raise SystemExit("Expected pack, consume or verify.")


if __name__ == "__main__":
    main(sys.argv[1], Path(sys.argv[2]).resolve())
