"""Cold boot the same two private disk images twice. Never execute text from the guest."""

import re
import subprocess
import sys
import time


def boot(command, attempt, expected):
    serial = f"boot-{attempt}.log"
    print(f"CUSTOS LAB boot {attempt}", flush=True)
    with open(serial, "w+b") as log:
        child = subprocess.Popen(
            [*command, "-serial", "file:" + serial],
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        pending = list(expected)
        deadline = time.monotonic() + 180
        try:
            while pending:
                line = log.readline(4096)
                if not line:
                    if child.poll() is not None:
                        raise SystemExit(f"QEMU exited {child.returncode} before {pending[0]}")
                    if time.monotonic() > deadline:
                        raise SystemExit(f"Timeout waiting for {pending[0]}")
                    time.sleep(0.5)
                    continue
                if log.tell() > 4 * 1024 * 1024:
                    raise SystemExit("Excessive guest output")
                if not line.endswith(b"\n") and len(line) < 4096:
                    log.seek(-len(line), 1)
                    time.sleep(0.1)
                    if time.monotonic() > deadline:
                        raise SystemExit(f"Incomplete output before {pending[0]}")
                    continue
                line = line.strip()
                if re.fullmatch(rb"CUSTOS LAB FAILED [A-Z_]{1,24} [0-9]{1,4}", line):
                    raise SystemExit(line.decode("ascii"))
                for message in (b"Kernel panic", b"ALERT!", b"(initramfs)", b"Timed out waiting for device"):
                    if message in line:
                        raise SystemExit("Ubuntu guest reported " + message.decode("ascii"))
                if line == ("CUSTOS LAB " + pending[0]).encode("ascii"):
                    print("CUSTOS LAB", pending.pop(0), flush=True)
                    deadline = time.monotonic() + 300
        finally:
            # Operate solely on this unprivileged child. The guest has synced both disks
            # at ORPHANED. No orderly guest shutdown can clean up the orphan for us.
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait()
                    raise SystemExit("QEMU did not close the temporary disks")


if __name__ == "__main__":
    boot(sys.argv[1:], 1, ["BOOT", "STARTED", "REFUSED", "GRANTED", "INSTALLED", "UPDATED",
                           "BOUND", "INSPECTED", "REVOKED", "SCOPED", "ORPHANED"])
    boot(sys.argv[1:], 2, ["BOOT", "REBOOTED", "RECOVERED", "PASSED"])
