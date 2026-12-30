"""Cut an isolated QEMU guest at a publication boundary, then cold-boot the same four raw files."""

import os
import re
import select
import signal
import subprocess
import sys
import time


CUT = re.compile(rb"CUSTOS POWER CUT ([a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}"
                 rb"(?::[a-f0-9]{64}){2}:(?:[a-f0-9]{64}|-))")
PASS = re.compile(rb"CUSTOS POWER PASS cache=(?:lost|kept) vault=(old|new) sets=([01]{2}) restores=([2-6])")


def markers(stream):
    # Read a pipe as bytes. Do not sleep between publication and the abrupt VM stop.
    deadline = time.monotonic() + 300
    total = 0
    pending = b""
    while True:
        left = deadline - time.monotonic()
        if left <= 0 or not select.select([stream], [], [], left)[0]:
            raise SystemExit("Power lab guest timeout")
        chunk = os.read(stream.fileno(), 8192)
        if not chunk:
            raise SystemExit("Guest exited before the expected marker")
        total += len(chunk)
        if total > 4 * 1024 * 1024:
            raise SystemExit("Excessive guest output")
        *lines, pending = (pending + chunk).split(b"\n")
        if len(pending) > 8192:
            raise SystemExit("Excessive guest line")
        for line in lines:
            line = line.rstrip(b"\r")
            if re.fullmatch(rb"CUSTOS POWER FAILED [A-Z_]{1,24} [0-9]{1,4}", line):
                raise SystemExit(line.decode("ascii"))
            if any(error in line for error in (b"Kernel panic", b"(initramfs)", b"ALERT!")):
                raise SystemExit("Guest boot failure")
            if line.startswith(b"CUSTOS POWER "):
                if line == b"CUSTOS POWER READY":
                    deadline = time.monotonic() + 900
                yield line


def boot(command, point, history, proof=None):
    phase = "after" if proof else "before"
    args = ("root=LABEL=CUSTOS_OS rw rootwait console=ttyS0,115200 loglevel=4 systemd.show_status=error "
            f"custos.powerlab=1 custos.phase={phase} custos.point={point} custos.history={history}")
    if proof:
        args += " custos.proof=" + proof

    print("CUSTOS POWER boot", phase, point, history, flush=True)
    with subprocess.Popen([*command, "-append", args], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL) as child:
        try:
            messages = markers(child.stdout)
            if next(messages) != b"CUSTOS POWER READY":
                raise SystemExit("Missing guest disk checks")
            print("CUSTOS POWER disks ready", flush=True)
            result = next(messages)
            if proof is None:
                match = CUT.fullmatch(result)
                if not match or match[1].endswith(b":-") != (point == "first"):
                    raise SystemExit("Unexpected publication checkpoint")
                # No signal to the guest OS or application, no shutdown and no host-issued sync.
                child.kill()
                if child.wait() != -signal.SIGKILL:
                    raise SystemExit("The VM was not stopped by SIGKILL")
                print("CUSTOS POWER stopped at", point, flush=True)
                return match[1].decode("ascii")
            verified = PASS.fullmatch(result)
            if not verified or next(messages) != b"CUSTOS POWER DONE":
                raise SystemExit("Incomplete post-boot verification")
            # Each destination must restore the retry, any baseline, and any surviving receipted set.
            pinned = verified[1] == b"new"
            expected = (4 if history == "prior" else 2) + (verified[2].count(b"1") if pinned else 0)
            if (int(verified[3]) != expected or (pinned and point != "vault")
                    or (point == "first" and verified[2].endswith(b"1"))):
                raise SystemExit("Inconsistent checkpoint or restore count")
            print(result.decode("ascii"), flush=True)
        finally:
            if child.poll() is None:
                child.kill()
                child.wait()


def main(point, history):
    if (os.geteuid() == 0 or os.environ.get("GITHUB_ACTIONS") != "true"
            or os.environ.get("CUSTOS_POWER_LAB") != "1" or point not in ("first", "both", "vault")
            or history not in ("prior", "fresh")):
        raise SystemExit("Disposable CI runner only")
    kvm = os.access("/dev/kvm", os.R_OK | os.W_OK)
    command = [
        "qemu-system-x86_64", "-no-user-config", "-nodefaults", "-display", "none", "-monitor", "none",
        "-nic", "none", "-no-reboot", "-serial", "stdio",
        "-sandbox", "on,obsolete=deny,elevateprivileges=deny,spawn=deny,resourcecontrol=deny",
        "-machine", "q35,accel=kvm" if kvm else "q35,accel=tcg", "-cpu", "host" if kvm else "max",
        "-smp", "2", "-m", "1536", "-smbios", "type=1,product=CUSTOS-POWER-LAB",
        "-kernel", "boot/kernel", "-initrd", "boot/initrd",
    ]
    for disk in ("os", "state", "first", "second"):
        command.extend(["-drive", f"file={disk}.img,format=raw,if=none,id={disk}",
                        "-device", f"virtio-blk-pci,drive={disk},serial=CUSTOS_{disk.upper()}"])
    print("CUSTOS POWER isolation", "KVM" if kvm else "TCG", flush=True)
    proof = boot(command, point, history)
    boot(command, point, history, proof)


if __name__ == "__main__":
    main(*sys.argv[1:])
