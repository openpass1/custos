"""The CI service, not the installer or interactive user, must have started the isolated reader."""
import os
from pathlib import Path
import sys
import time


def check(version, executable, logs):
    if (executable.is_symlink() or not executable.is_file()
            or not os.access(executable, os.X_OK)):
        raise ValueError(f"{executable}: missing or not executable")
    if os.name == "posix":
        info = executable.stat()
        if info.st_uid != 0 or info.st_mode & 0o6022:
            raise ValueError(f"{executable}: unexpected ownership or mode")

    # The service socket can be ready before IHostedLifecycleService.StartedAsync.
    expected = f"Snapshot parser isolation verified for {version}"
    for _ in range(25):
        for log in logs.glob("service-*.log"):
            with log.open(encoding="utf-8", errors="replace") as stream:
                if any(line.rstrip().endswith(expected) for line in stream):
                    print(expected)
                    return
        time.sleep(1)
    raise RuntimeError(f"No isolation confirmation from the installed service for {version} in {logs}")


if __name__ == "__main__":
    check(sys.argv[1], Path(sys.argv[2]), Path(sys.argv[3]))
