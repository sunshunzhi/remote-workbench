"""Run the Release checks against two temporary loopback SSH/SFTP servers."""

import pathlib
import subprocess
import sys
import tempfile
import time


def main():
    tests = pathlib.Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory(prefix="workbench-ssh-") as directory:
        root = pathlib.Path(directory)
        check = ["dotnet", "run", "--no-build", "--project", tests / "Check.csproj", "-c", "Release", "--"]
        if sys.argv[1:] == ["--command-ui"]:
            subprocess.run([*check, "--command-ui", root], check=True, timeout=70)
            return
        server = subprocess.Popen([sys.executable, tests / "lab.py", root])
        try:
            deadline = time.monotonic() + 30
            while not (root / "lab" / "ready").exists():
                if server.poll() is not None or time.monotonic() >= deadline:
                    raise RuntimeError("Local SSH fixtures failed to start")
                time.sleep(0.1)
            subprocess.run([*check, root], check=True, timeout=150)
        finally:
            server.terminate()
            server.wait(timeout=10)


if __name__ == "__main__":
    main()
