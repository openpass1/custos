import os, platform, subprocess, sys, time
from pathlib import Path
phase, *pid_args = sys.argv[1:]
pids = [int(x) for x in pid_args]
if len(pids) != 2 or len(set(pids)) != 2 or min(pids) < 2:
    raise RuntimeError("Need distinct GUI and agent processes")
def sample(pid):
    if platform.system() == "Linux":
        fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
        if fields[0] == "Z":
            raise RuntimeError("Process has exited")
        return (int(fields[11]) + int(fields[12])) / os.sysconf('SC_CLK_TCK'), fields[19]
    stamp = subprocess.check_output(["ps", "-p", str(pid), "-o", "lstart="], text=True).strip()
    raw = subprocess.check_output(["ps", "-p", str(pid), "-o", "time="], text=True).strip()
    seconds = 0.0
    for part in raw.split(':'):
        seconds = seconds * 60 + float(part)
    return seconds, stamp
before = [sample(pid) for pid in pids]
last = time.monotonic()
values = [[], []]
for i in range(3):
    time.sleep(20)
    after = [sample(pid) for pid in pids]
    now = time.monotonic()
    for j in range(2):
        assert after[j][1] == before[j][1] and after[j][0] >= before[j][0]
        values[j].append(100 * (after[j][0] - before[j][0]) / (now - last))
    before = after
    last = now
for name, pid, data in zip(["GUI", "agent"], pids, values):
    print(f"CPU {platform.system()} {platform.machine()} {phase} {name} pid={pid} avg={sum(data)/3:.3f}% one-core " + ", ".join(f"{n:.3f}%" for n in data))
if any(sum(1 for v in group if v >= 50) >= 2 for group in values):
    raise RuntimeError("Sustained half a core while idle")
