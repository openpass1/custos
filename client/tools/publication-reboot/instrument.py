"""Insert three blocking checkpoints into an unpacked test copy, never the checkout or release build."""
from pathlib import Path


def checkpoint(point, run_id):
    return f"""
                if (System.Environment.GetEnvironmentVariable("CUSTOS_POWER_GATE") is string {point}Gate
                    && System.IO.File.Exists(System.IO.Path.Combine({point}Gate, "{point}")))
                {{
                    System.IO.File.WriteAllText(System.IO.Path.Combine({point}Gate, "cut"), {run_id});
                    System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
                }}
"""


def surround(file, statement, before="", after=""):
    path = Path("src", file)
    code = path.read_text()
    if code.count(statement) != 1 or "CUSTOS_POWER_GATE" in code:
        raise RuntimeError(f"Unexpected publication path in {file}")
    path.write_text(code.replace(statement, before + statement + after))


if __name__ == "__main__":
    if Path.cwd() in Path(__file__).resolve().parents or (Path.cwd().parent / ".git").exists():
        raise RuntimeError("Run only in the temporary client tree")
    surround("Custos.Core/Backup/BackupEngine.cs",
             "store.MoveFolder(target.WriteFolder, target.SetFolder);",
             after=checkpoint("first", "run.Request.RunId"))
    surround("Custos.Service/Agent/AgentService.cs",
             "protectedApplicationReceipts = FinishApplicationRun(task, result, runId);",
             before=checkpoint("both", "runId"), after=checkpoint("vault", "runId"))
