using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Tests;

[Collection(nameof(MessagesCultureTests))]
public sealed class RecoveryFileTests
{
    private static readonly RecoveryReceipt Full = new("task-1", "full", "disk_1", "Monday", "folder", new string('a', 64), null);
    private static readonly RecoveryReceipt Next = Full with
    {
        RunId = "next", PreviousRunId = "full", SetName = "Tuesday", Storage = ArchiveFormats.Zip, ManifestSha256 = new string('B', 64),
    };

    private static void Reject(Action action)
    {
        var error = Assert.Throws<InvalidDataException>(action);
        Assert.Equal(Messages.RecoveryUnverified, error.Message);
        Assert.Null(error.InnerException);
    }

    private static void RejectBundle(RecoveryBundle bundle)
    {
        Reject(() => RecoveryFile.Validate(bundle));
        Reject(() => RecoveryFile.Write(bundle));
    }

    private static RecoveryBundle Chain(int length)
    {
        var sets = new List<RecoveryReceipt>();
        for (int i = 0; i < length; ++i)
        {
            string index = i.ToString(CultureInfo.InvariantCulture);
            sets.Add(Full with { RunId = "run-" + index, SetName = "Set " + index, PreviousRunId = sets.LastOrDefault()?.RunId });
        }
        return new RecoveryBundle(1, sets);
    }

    [Fact]
    public void The_file_contains_only_exact_receipts_in_order_and_round_trips_unicode_on_any_os()
    {
        var last = Next with { PreviousRunId = "next", RunId = "last", Storage = "7z", SetName = "Заказы e\u0301 📁" };
        var bundle = new RecoveryBundle(1, [Full, Next with { SetName = Full.SetName }, last]);
        byte[] bytes = RecoveryFile.Write(bundle);
        Assert.Equal(".custos-receipt", RecoveryFile.Extension);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        Assert.Equal(["kind", "schema", "sets"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("custos.recovery-receipt", root.GetProperty("kind").GetString());
        var first = root.GetProperty("sets")[0];
        Assert.Equal(["task_id", "run_id", "destination_id", "set_name", "storage", "manifest_sha256", "previous_run_id"],
            first.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("previous_run_id").ValueKind);
        var read = RecoveryFile.Read(bytes);
        Assert.Equal(1, read.Schema);
        Assert.Equal(bundle.Sets, read.Sets);
        Assert.Equal(bytes, RecoveryFile.Write(read));
        read.Sets.Clear();
        Assert.Equal(last, bundle.Sets[^1]);
    }

    [Theory]
    [InlineData("custos.recovery-receipt", "other")]
    [InlineData("\"schema\":1", "\"schema\":2")]
    [InlineData("\"schema\":1", "\"schema\":\"1\"")]
    [InlineData("\"schema\":1", "\"schema\":1,\"schema\":1")]
    [InlineData("\"sets\":[", "\"private\":\"sensitive\",\"sets\":[")]
    [InlineData("\"sets\":[", "\"sets\":[null,")]
    [InlineData("\"task_id\"", "\"Task_Id\"")]
    [InlineData("\"task_id\"", "\"run_id\"")]
    [InlineData("\"run_id\":", "\"r\\u0075n_id\":\"private\",\"run_id\":")]
    [InlineData("\"task_id\":", "\"path\":\"/private\",\"task_id\":")]
    [InlineData("\"task-1\"", "null")]
    [InlineData("\"task-1\"", "{}")]
    [InlineData("\"disk_1\"", "5")]
    [InlineData("\"folder\"", "\"7zip\"")]
    [InlineData("\"Monday\"", "\"\\uD800\"")]
    [InlineData("\"Monday\"", "\"..\\u002Fprivate\"")]
    [InlineData(",\"previous_run_id\":null", "")]
    [InlineData("\"previous_run_id\":null", "\"previous_run_id\":\"unknown\"")]
    [InlineData("\"previous_run_id\":null", "\"previous_run_id\":false")]
    [InlineData("\"previous_run_id\":null", "\"previous_run_id\":null,")]
    public void Untrusted_json_cannot_extend_or_change_the_contract(string original, string replacement)
    {
        string json = Encoding.UTF8.GetString(RecoveryFile.Write(new(1, [Full])));
        Assert.Contains(original, json, StringComparison.Ordinal);
        byte[] altered = Encoding.UTF8.GetBytes(json.Replace(original, replacement, StringComparison.Ordinal));
        Reject(() => RecoveryFile.Read(altered));
    }

    [Fact]
    public void Local_opening_returns_canonical_bytes_and_rejects_wrong_files_and_links()
    {
        using var temp = new TempFolder(physicalRoot: true);
        string folder = temp.Combine("folder");
        Directory.CreateDirectory(folder);
        string name = "saved" + RecoveryFile.Extension;
        string path = Path.Combine(folder, name);
        var bundle = new RecoveryBundle(1, [Full with { SetName = "Отчёт~" }]);
        byte[] canonical = RecoveryFile.Write(bundle);
        string raw = Encoding.UTF8.GetString(RecoveryFile.Write(new(1, [Full]))).Replace("Monday", "Отчёт~", StringComparison.Ordinal);
        File.WriteAllText(path, raw);
        Assert.Equal(canonical, RecoveryFile.ReadLocal(path));
        Assert.Equal(raw, File.ReadAllText(path));
        Reject(() => RecoveryFile.ReadLocal(name));
        Reject(() => RecoveryFile.ReadLocal(@"\\host\share\saved.custos-receipt"));
        File.WriteAllBytes(path + ".txt", canonical);
        Reject(() => RecoveryFile.ReadLocal(path + ".txt"));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            string alias = temp.Combine(name);
            File.CreateSymbolicLink(alias, path);
            Reject(() => RecoveryFile.ReadLocal(alias));
            Directory.CreateSymbolicLink(temp.Combine("linked"), folder);
            Reject(() => RecoveryFile.ReadLocal(temp.Combine("linked", name)));
        }
        File.WriteAllBytes(path, new byte[RecoveryFile.MaxBytes + 1]);
        Reject(() => RecoveryFile.ReadLocal(path));
        File.Delete(path);
        Reject(() => RecoveryFile.ReadLocal(path));
    }

    [Fact]
    public void Bad_encodings_truncated_extra_and_oversized_input_have_one_safe_error()
    {
        byte[] data = RecoveryFile.Write(new(1, [Full]));
        Reject(() => RecoveryFile.Read(null!));
        Reject(() => RecoveryFile.Read([]));
        Reject(() => RecoveryFile.Read([0xef, 0xbb, 0xbf, .. data]));
        Reject(() => RecoveryFile.Read(data[..^1]));
        Reject(() => RecoveryFile.Read([.. data, .. data]));
        Reject(() => RecoveryFile.Read(new byte[RecoveryFile.MaxBytes + 1]));
        Reject(() => RecoveryFile.Read("""{"kind":"custos.recovery-receipt","schema":1,"sets":[]}"""u8.ToArray()));
        data[data.AsSpan().IndexOf("Monday"u8)] = 0xff;
        Reject(() => RecoveryFile.Read(data));
    }

    [Fact]
    public void A_chain_has_one_task_one_destination_and_exact_predecessors_without_collisions()
    {
        RejectBundle(null!);
        RejectBundle(new(1, null!));
        RejectBundle(new(1, []));
        RejectBundle(new(1, [null!]));
        RejectBundle(new(2, [Full]));
        RejectBundle(new(1, [Next]));
        RejectBundle(new(1, [Full, Next with { PreviousRunId = null }]));
        RejectBundle(new(1, [Full, Next with { PreviousRunId = "FULL" }]));
        RejectBundle(new(1, [Full, Next with { TaskId = "Task-1" }]));
        RejectBundle(new(1, [Full, Next with { DestinationId = "disk_2" }]));
        RejectBundle(new(1, [Full, Next with { Storage = "folder", SetName = "MONDAY" }]));
        RejectBundle(new(1, [Full, Next, Full with { RunId = "FULL", SetName = "Wednesday", PreviousRunId = "next" }]));
        var chain = Chain(3);
        chain.Sets.RemoveAt(1);
        RejectBundle(chain);
        var changed = Encoding.UTF8.GetString(RecoveryFile.Write(new(1, [Full, Next])))
            .Replace("\"previous_run_id\":\"full\"", "\"previous_run_id\":\"other\"", StringComparison.Ordinal);
        Reject(() => RecoveryFile.Read(Encoding.UTF8.GetBytes(changed)));
    }

    [Fact]
    public void Individual_history_entries_reject_paths_ambiguous_names_and_incomplete_hashes()
    {
        RecoveryFile.ValidateSet(Next);
        RecoveryReceipt[] invalid =
        [
            Full with { TaskId = "../private" }, Full with { TaskId = "" }, Full with { RunId = @"C:\private" },
            Full with { DestinationId = new string('a', 65) }, Full with { DestinationId = "host@domain" },
            Next with { PreviousRunId = "/private" }, Next with { PreviousRunId = "NEXT" },
            Full with { SetName = @"\\host\share" }, Full with { SetName = "/var/private" },
            Full with { SetName = "file:stream" }, Full with { SetName = ".." }, Full with { SetName = "name." },
            Full with { SetName = "name\nprivate" }, Full with { SetName = "\u202eprivate" },
            Full with { SetName = "\ud800" }, Full with { SetName = new string('a', 256) },
            Full with { Storage = "ZIP" }, Full with { Storage = "local" },
            Full with { ManifestSha256 = new string('f', 63) }, Full with { ManifestSha256 = new string('G', 64) },
        ];
        foreach (var set in invalid)
        {
            Reject(() => RecoveryFile.ValidateSet(set));
        }
    }

    [Fact]
    public void Link_count_and_the_exact_encoded_byte_budget_apply_at_read_write_and_validation()
    {
        Assert.Equal(512, RecoveryFile.MaxSets);
        Assert.Equal(512 * 1024, RecoveryFile.MaxBytes);
        RejectBundle(Chain(513));
        byte[] data = RecoveryFile.Write(Chain(512));
        Assert.Equal(512, RecoveryFile.Read(data).Sets.Count);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            RecoveryFile.WriteSet(writer, Full with { RunId = "extra", SetName = "extra", PreviousRunId = "run-511" });
        }
        byte[] extra = [.. data[..^2], (byte)',', .. buffer.ToArray(), (byte)']', (byte)'}'];
        Reject(() => RecoveryFile.Read(extra));

        var large = Chain(512);
        for (int i = 0; i < large.Sets.Count; ++i)
        {
            large.Sets[i] = large.Sets[i] with { SetName = large.Sets[i].SetName + new string('я', 200) };
        }
        RejectBundle(large);
    }

    [Fact]
    public void A_maximum_receipt_fits_the_actual_pipe_envelope_in_both_directions()
    {
        var bundle = Chain(512);
        int extra = RecoveryFile.MaxBytes - RecoveryFile.Write(bundle).Length;
        for (int i = 0; i < bundle.Sets.Count && extra > 0; ++i)
        {
            // Both characters would frequently produce '+' in base64 if emitted as raw UTF-8.
            int escaped = Math.Min(190, extra / 6);
            int plain = extra % 6;
            string suffix = new string(i % 2 == 0 ? '~' : 'о', escaped) + new string('x', plain);
            bundle.Sets[i] = bundle.Sets[i] with { SetName = bundle.Sets[i].SetName + suffix };
            extra -= escaped * 6 + plain;
        }
        byte[] bytes = RecoveryFile.Write(bundle);
        Assert.Equal(RecoveryFile.MaxBytes, bytes.Length);
        Assert.DoesNotContain('+', Convert.ToBase64String(bytes));
        Assert.Equal(bytes, RecoveryFile.Write(RecoveryFile.Read(bytes)));
        bundle.Sets[0] = bundle.Sets[0] with { SetName = bundle.Sets[0].SetName + "x" };
        RejectBundle(bundle);

        var json = IpcJsonContext.Default;
        string path = new('я', 4096);
        var restore = new RestoreStartRequest { Folder = path, Location = path, Where = path, TargetFolder = path };
        var request = new RecoveryRequest(restore, bytes);
        foreach (string method in new[] { PipeProtocol.Methods.RecoveryStart, PipeProtocol.Methods.RecoveryPreview })
        {
            var message = PipeMessage.Request(long.MaxValue, method, request, json.RecoveryRequest);
            byte[] frame = JsonSerializer.SerializeToUtf8Bytes(message, json.PipeMessage);
            Assert.InRange(frame.Length, bytes.Length, PipeProtocol.MaxRequestBytes);
            var received = JsonSerializer.Deserialize(frame, json.PipeMessage)!;
            Assert.Equal(bytes, received.GetData(json.RecoveryRequest).Receipt);
        }
        var reply = PipeMessage.Success(long.MaxValue, new RecoveryExportResult(bytes), json.RecoveryExportResult);
        byte[] response = JsonSerializer.SerializeToUtf8Bytes(reply, json.PipeMessage);
        Assert.InRange(response.Length, bytes.Length, PipeProtocol.MaxMessageBytes);
        Assert.Equal(bytes, JsonSerializer.Deserialize(response, json.PipeMessage)!.GetData(json.RecoveryExportResult).Receipt);
    }
}
