using AiFAX;
using System.Drawing.Imaging;
using PdfSharp.Pdf.IO;
using System.Text.Json;
using Encoder = System.Drawing.Imaging.Encoder;

using var first = new Bitmap(800, 550);
first.SetResolution(200, 100);
using (var g = Graphics.FromImage(first)) g.Clear(Color.White);
using var second = new Bitmap(800, 1100);
using (var g = Graphics.FromImage(second)) g.Clear(Color.Blue);
using var data = new MemoryStream();
var codec = ImageCodecInfo.GetImageEncoders().Single(x => x.MimeType == "image/tiff");
using var options = new EncoderParameters(1);
void Flag(EncoderValue value) => options.Param[0] = new EncoderParameter(Encoder.SaveFlag, (long)value);
Flag(EncoderValue.MultiFrame);
first.Save(data, codec, options);
Flag(EncoderValue.FrameDimensionPage);
first.SaveAdd(second, options);
Flag(EncoderValue.Flush);
first.SaveAdd(options);
data.Position = 0;
using var src = Image.FromStream(data);
var fax = new Fax();
fax.Lines(0).Add([new(10, 10), new(110, 110)]);
fax = JsonSerializer.Deserialize<Fax>(JsonSerializer.Serialize(fax));
using var bmp = fax.Marked(src, 0);
if (bmp.Height != 1100 || bmp.GetPixel(50, 50).ToArgb() != Color.Crimson.ToArgb()) throw new Exception("DPI/ink");
using var next = fax.Marked(src, 1);
if (next.GetPixel(50, 50).B != 255) throw new Exception("page");
var path = Path.Combine(AppContext.BaseDirectory, "sample.pdf");
fax.Export(src, path);
using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import);
if (pdf.PageCount != 2) throw new Exception("PDF");
Console.WriteLine("PASS: TIFF, DPI, ink, JSON, PDF");


var root = Directory.CreateTempSubdirectory("AiFaxTest").FullName;
var inbox = Directory.CreateDirectory(Path.Combine(root,"Brother")).FullName;
var records = Directory.CreateDirectory(Path.Combine(root,"Data")).FullName;
var sample = Path.Combine(inbox, "sample.tif");
var archive = Path.Combine(root, "アーカイブ");
Directory.CreateDirectory(archive);
File.WriteAllBytes(sample, data.ToArray());
var collision = Path.Combine(archive, "sample.tif");
File.WriteAllText(collision, "original");
var key = Mailbox.Key(new FileInfo(sample));
fax.Marks[1] = [new(Color.Green.ToArgb(), 12, [new(10, 10), new(110, 110)]), new(Color.Black.ToArgb(), 32, [new(200, 200)], "確認済", "Yu Gothic UI")];
fax.Analysis = new("送信元", "件名", "高", "本文");
var folders = new Settings { Folder = inbox, ArchiveFolder = archive, DataFolder = records };
Storage.Validate(folders);
try { Storage.Validate(folders with { DataFolder = Path.Combine(inbox, "sub") }); throw new Exception("unsafe path"); }
catch (ArgumentException) { }
Fax.Save(key, fax, root);
Fax.Save("settings.json", folders, root);
using (var legacy = new FaxStore(root))
{
    if (legacy.Count() != 1 || legacy.CopyTo(records) != 0) throw new Exception("migration");
}
using (var legacy = new FaxStore(root))
    if (legacy.CopyTo(records) != 1) throw new Exception("collision");
using (var store = new FaxStore(records))
{
    if (store.Capture(inbox, default) != null || store.Capture(inbox, default) != null ||
        store.Entries(inbox).Count != 1 || !store.Bytes(key).SequenceEqual(data.ToArray()) ||
        store.Load(key).Analysis.Subject != "件名" || Directory.GetFiles(inbox).Length != 1)
        throw new Exception("storage migration");
}
Console.WriteLine("PASS: SQLite, JSON migration, deduplication, settings exclusion");
var entry = Mailbox.Describe(new FileInfo(sample));
try { Mailbox.Move(entry, [1], archive, records, false); throw new Exception("changed file"); } catch (IOException) { }
var moved = Mailbox.Move(entry, data.ToArray(), archive, records, false);
if (File.Exists(sample) || File.ReadAllText(collision) != "original") throw new Exception("collision");
var restored = Mailbox.Move(Mailbox.Describe(new FileInfo(moved)), data.ToArray(), inbox, records, true);
var restoredEntry = Mailbox.Describe(new FileInfo(restored));
File.Delete(restored);
Fax loaded;
using (var store = new FaxStore(records))
{
    var shared = new HashSet<string>();
    if (store.Capture(inbox, default, shared) != null || shared.Count != 0) throw new Exception("removed original");
    string destination = Path.Combine(root, "Copy");
    store.CopyTo(destination);
    using (var copy = new FaxStore(destination))
    {
        if (!copy.Bytes(restoredEntry.Key).SequenceEqual(data.ToArray()) || copy.Load(restoredEntry.Key).Analysis.Subject != "件名")
            throw new Exception("copy with image");
    }
    File.Delete(Path.Combine(destination, FaxStore.Filename));
    Directory.Delete(destination);
    Console.WriteLine("PASS: backup-only state and database copy including TIFF");
    if (!store.Bytes(restoredEntry.Key).SequenceEqual(data.ToArray())) throw new Exception("backup");
    loaded = store.Load(restoredEntry.Key);
}
File.WriteAllText(restored, "replacement");
var saved = Mailbox.Move(restoredEntry, data.ToArray(), archive, records, false);
if (!File.ReadAllBytes(saved).SequenceEqual(data.ToArray()) || File.ReadAllText(restored) != "replacement")
    throw new Exception("replacement");
using (var store = new FaxStore(records))
{
    if (store.Entries(inbox).Count != 0) throw new Exception("orphan");
    store.Remove(Mailbox.Key(new FileInfo(saved)));
    if (store.Count() != 0) throw new Exception("delete");
}
File.Delete(saved);
Console.WriteLine("PASS: staff deletion, archive from backup, replacement protection");
using var annotated = loaded.Marked(src, 1);
if (annotated.GetPixel(50, 50).G != 128 || loaded.Analysis.Subject != "件名" || !Enumerable.Range(200, 140).Any(x => Enumerable.Range(200, 50).Any(y => annotated.GetPixel(x, y).B < 100))) throw new Exception("annotations");
File.Delete(restored);
var oldFax = Path.Combine(inbox, "old.tif");
var fresh = Path.Combine(inbox, "fresh.tif");
var disabled = Path.Combine(inbox, "off.tif");
File.WriteAllBytes(oldFax, data.ToArray());
const string scope = "test-scope";
using (var store = new FaxStore(records))
{
    store.ExcludeExisting(inbox, scope);
    store.Capture(inbox, default, session: scope);
    if (store.Claim(scope) != null) throw new Exception("existing fax sent");
    File.WriteAllBytes(disabled, data.ToArray());
    store.Capture(inbox, default);
    File.WriteAllBytes(fresh, data.ToArray());
    store.Capture(inbox, default, session: scope);
}
using (var store = new FaxStore(records))
{
    if (store.Claim("") != null || store.Claim("different") != null ||
        store.Claim(scope) != Mailbox.Key(new FileInfo(fresh)) || store.Claim(scope) != null)
        throw new Exception("auto queue");
    store.Capture(inbox, default, session: scope);
    if (store.Claim(scope) != null) throw new Exception("duplicate");
}
// Simulate share loss without touching network settings or a live Brother folder.
var offline = Path.Combine(root, "offline");
var originalKey = Mailbox.Key(new FileInfo(fresh));
for (int cycle = 0; cycle < 3; cycle++)
{
    Directory.Move(inbox, offline);
    try
    {
        using var disconnected = new FaxStore(records);
        try { disconnected.Capture(inbox, default, session: scope); throw new Exception("offline not detected"); }
        catch (DirectoryNotFoundException) { }
        if (disconnected.Claim(scope) != null || disconnected.Entries(inbox).Count != 3)
            throw new Exception("offline replay");
    }
    finally { Directory.Move(offline, inbox); }
    using var reconnected = new FaxStore(records);
    reconnected.Capture(inbox, default, session: scope);
    if (reconnected.Claim(scope) != null || reconnected.Entries(inbox).Count != 3)
        throw new Exception("reconnect replay");
}
Console.WriteLine("PASS: 3 disconnect/reconnect cycles after send started");
File.SetLastWriteTimeUtc(fresh, File.GetLastWriteTimeUtc(fresh).AddSeconds(5));
using (var store = new FaxStore(records))
{
    var present = new HashSet<string>();
    store.Capture(inbox, default, present, scope);
    if (store.Entries(inbox).Count != 3 || store.Claim(scope) != null || !present.Contains(originalKey))
        throw new Exception("timestamp-only change duplicated a fax");
}
using (var store = new FaxStore(records))
{
    store.Capture(inbox, default, session: scope);
    var prior = store.Entries(inbox).Single(e => e.Key == originalKey);
    if (!Mailbox.OriginalPresent(store, prior) || store.Claim(scope) != null)
        throw new Exception("reopened source mapping");
    using var verified = Mailbox.OpenVerified(store, fresh, originalKey, data.ToArray());
}
var queued = Path.Combine(inbox, "queued.tif");
using (var writing = File.Open(queued, FileMode.CreateNew, FileAccess.Write, FileShare.None))
{
    writing.Write(data.ToArray());
    using var store = new FaxStore(records);
    if (store.Capture(inbox, default, session: scope) == null || store.Claim(scope) != null || store.Count() != 3)
        throw new Exception("incomplete file scheduled");
}
using (var store = new FaxStore(records))
    store.Capture(inbox, default, session: scope);
File.SetLastWriteTimeUtc(queued, File.GetLastWriteTimeUtc(queued).AddMinutes(2));
using (var store = new FaxStore(records))
{
    store.Capture(inbox, default, session: scope);
    if (store.Claim(scope) == null || store.Claim(scope) != null || store.Count() != 4)
        throw new Exception("queued duplicate");
}
File.Delete(queued);
using (var changed = new Bitmap(64, 64)) changed.Save(fresh, ImageFormat.Tiff);
using (var store = new FaxStore(records))
{
    store.Capture(inbox, default, session: scope);
    if (store.Claim(scope) != Mailbox.Key(new FileInfo(fresh)) || store.Claim(scope) != null || store.Count() != 5)
        throw new Exception("distinct fax missed");
}
Console.WriteLine("PASS: timestamp drift, source verification, busy file, queued once, replacement");
File.Delete(oldFax);
File.Delete(disabled);
File.Delete(fresh);
Console.WriteLine("PASS: opt-in queue, baseline exclusion, restart, destination change, no replay");
File.Delete(Path.Combine(records, FaxStore.Filename));
File.Delete(Path.Combine(root, FaxStore.Filename));
File.Delete(collision);
Directory.Delete(archive);
File.Delete(Path.Combine(root, key));
File.Delete(Path.Combine(root, "settings.json"));
Directory.Delete(records);
Directory.Delete(inbox);
Directory.Delete(root);
Console.WriteLine("PASS: archive, restore, collision, change detection, text and color");

var config = new Settings { Server = "https://localhost/proxy/v1", Port = 4443 };
using var http = new HttpClient(new FakeHandler()) { BaseAddress = config.Endpoint() };
if ((await Gateway.Models(http, default)).Single() != "vision" ||
    await Gateway.ReadPage(http, "vision", "test", [1], 1, 1, default) != "ok") throw new Exception("api");
await Gateway.ReadPage(http, "ollama", "test", [1], 1, 1, default, ThinkingMode.OllamaOff);
await Gateway.ReadPage(http, "compat", "test", [1], 1, 1, default, ThinkingMode.OpenAiNone);
using var checkTimeout = (config with { TimeoutMinutes = 12 }).Connect();
if (checkTimeout.Timeout != TimeSpan.FromMinutes(12)) throw new Exception("timeout");
Console.WriteLine("PASS: model list, chat completions, thinking modes and timeout");

var ui = new Thread(() =>
{
    using var form = new Form1();
    form.PerformLayout();
    var split = form.Controls.OfType<SplitContainer>().Single();
    var version = typeof(Form1).Assembly.GetName().Version;
    var caption = $"AiFAX  v{version.ToString(version.Revision > 0 ? 4 : 3)}";
    if (!form.Text.StartsWith(caption) || !form.Text.EndsWith("受信トレイ")) throw new Exception("version");
    var selector = split.Panel1.Controls.OfType<ToolStrip>().Single().Items.OfType<ToolStripComboBox>().Single();
    selector.SelectedIndex = 1;
    if (!form.Text.StartsWith(caption) || !form.Text.EndsWith("アーカイブ")) throw new Exception("archive version");
    Console.WriteLine("PASS: " + form.Text);
    var list = split.Panel1.Controls.OfType<ListView>().Single();
    if (list.ContextMenuStrip.Items.Count < 7 || split.Orientation != Orientation.Vertical) throw new Exception("layout");
    var toolbar = form.Controls.OfType<ToolStrip>().Single(t => t.Dock == DockStyle.Top);
    if (toolbar.Items.Cast<ToolStripItem>().Last().Alignment != ToolStripItemAlignment.Right) throw new Exception("settings");
    Console.WriteLine("PASS: main form, layout, menu");
});
ui.SetApartmentState(ApartmentState.STA);
ui.Start();
ui.Join();

sealed class FakeHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri.AbsoluteUri == "https://localhost:4443/proxy/v1/models" && request.Method == HttpMethod.Get)
            return new() { Content = new StringContent("""{"data":[{"id":"vision"}]}""") };
        if (request.RequestUri.AbsoluteUri != "https://localhost:4443/proxy/v1/chat/completions" || request.Method != HttpMethod.Post) throw new Exception("url");
        using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
        if (json.RootElement.GetProperty("messages")[1].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString() != "data:image/png;base64,AQ==") throw new Exception("image");
        string name = json.RootElement.GetProperty("model").GetString();
        bool hasThink = json.RootElement.TryGetProperty("think", out var think);
        bool hasEffort = json.RootElement.TryGetProperty("reasoning_effort", out var effort);
        if (hasThink != (name == "ollama") || hasEffort != (name == "compat") ||
            (hasThink && think.GetBoolean()) || (hasEffort && effort.GetString() != "none"))
            throw new Exception("thinking mode");
        return new() { Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}""") };
    }
}
