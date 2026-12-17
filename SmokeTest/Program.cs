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
using (var oldDb = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(records, FaxStore.Filename)};Pooling=False"))
{
    oldDb.Open();
    using var create = oldDb.CreateCommand();
    create.CommandText = """
        CREATE TABLE fax(id TEXT PRIMARY KEY, is_read INTEGER, sender TEXT, subject TEXT, priority TEXT, body TEXT, ink TEXT, marks TEXT);
        INSERT INTO fax VALUES('rotate',1,NULL,NULL,NULL,NULL,'{}','{}');
        """;
    create.ExecuteNonQuery();
}
using (var store = new FaxStore(records))
{
    var old = store.Load("rotate");
    if (!old.Read || old.LeftTurns.Count != 0) throw new Exception("rotation migration");
    old.Ink = fax.Ink;
    old.Marks[0] = [new(Color.Green.ToArgb(), 12, [new(200, 100), new(200, 300)]),
        new(Color.Black.ToArgb(), 32, [new(300, 400)], "FAX", "Arial", FrameWidth: 150)];
    store.Save("rotate", old.RotatedLeft(0, bmp.Width));
}
using (var store = new FaxStore(records))
{
    var rotated = store.Load("rotate");
    using var landscape = rotated.Marked(src, 0);
    using var portrait = rotated.Marked(src, 1);
    if (landscape.Size != new Size(1100, 800) || portrait.Size != next.Size ||
        landscape.GetPixel(50, 750).ToArgb() != Color.Crimson.ToArgb() ||
        landscape.GetPixel(200, 600).ToArgb() != Color.Green.ToArgb()) throw new Exception("rotated strokes");
    using var g = Graphics.FromImage(landscape);
    var frame = rotated.Marks[0][1].TextBounds(g);
    if (frame.Location != new Point(400, 350) || frame.Height != 150 ||
        !Enumerable.Range(400, 45).Any(x => Enumerable.Range(420, 80).Any(y => landscape.GetPixel(x, y).R < 100)))
        throw new Exception("rotated text");
    string output = Path.Combine(root, "rotated.pdf");
    rotated.Export(src, output);
    using (var doc = PdfReader.Open(output, PdfDocumentOpenMode.Import))
        if (doc.Pages[0].Width.Point <= doc.Pages[0].Height.Point || doc.Pages[1].Width.Point >= doc.Pages[1].Height.Point)
            throw new Exception("rotated PDF");
    File.Delete(output);
    var reset = rotated.RotatedLeft(0, 1100).RotatedLeft(0, 800).RotatedLeft(0, 1100);
    if (reset.LeftTurns.Count != 0 || reset.Marks[0][1].LeftTurns != 0 ||
        reset.Marks[0][1].Points[0] != new Point(300, 400) || reset.Ink[0][0][0] != new Point(10, 10))
        throw new Exception("four turns");
    store.Remove("rotate");
}
Console.WriteLine("PASS: rotation migration, persistence, text, strokes, page isolation, PDF and four turns");
{
    var clock = new ReceiptClock();
    var delay = new ReceiptDelay(clock);
    var writingPath = Path.Combine(inbox, "FAX_0000000000_20261215_120102.tif");
    void Poll(int seconds, bool expected = false, bool locked = false)
    {
        clock.Advance(seconds);
        using var store = new FaxStore(records);
        var warning = store.Capture(inbox, default, delay: delay);
        if ((warning != null) != locked || store.Entries(inbox).Count != (expected ? 1 : 0))
            throw new Exception("receipt delay or file sharing: " + warning);
    }
    var temporary = Path.ChangeExtension(writingPath, null) + "_tmp.tif";
    first.Save(temporary, ImageFormat.Tiff);
    using (File.Open(temporary, FileMode.Open, FileAccess.Write, FileShare.None))
    {
        Poll(0);
        Poll(30);
    }
    Poll(3);
    File.Move(temporary, writingPath);
    using (File.Open(writingPath, FileMode.Open, FileAccess.Write, FileShare.None))
    {
        Poll(0);
        Poll(9);
    }
    File.WriteAllBytes(writingPath, data.ToArray());
    Poll(1);
    Poll(9);
    File.SetLastWriteTimeUtc(writingPath, File.GetLastWriteTimeUtc(writingPath).AddSeconds(2));
    using (File.Open(writingPath, FileMode.Open, FileAccess.Write, FileShare.None))
    {
        Poll(1);
        Poll(9);
        Poll(1, locked: true);
    }
    using (File.Open(writingPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        Poll(3, expected: true);
    File.Delete(writingPath);
    using var store = new FaxStore(records);
    var receiptKey = store.Entries(inbox).Single().Key;
    if (!store.Bytes(receiptKey).SequenceEqual(data.ToArray())) throw new Exception("shared receipt bytes");
    store.Remove(receiptKey);
}
Console.WriteLine("PASS: Brother temporary TIFF exclusion, rename, receipt delay, size and timestamp changes, exclusive lock retry and concurrent writer");
var receiving = Path.Combine(inbox, "receiving.tif");
first.Save(receiving, ImageFormat.Tiff);
var receivedAt = File.GetLastWriteTimeUtc(receiving);
using (var store = new FaxStore(records))
{
    var present = new HashSet<string>();
    store.Capture(inbox, default, present);
    var partial = store.Entries(inbox).Single();
    if (!present.SetEquals([partial.Key])) throw new Exception("first capture");
    if (!store.UnreadInbox(inbox, present).SetEquals([partial.Key]) || store.UnreadInbox(inbox, []).Count != 0)
        throw new Exception("badge must count only unread originals");
    store.Save(partial.Key, new Fax { Read = true });
    if (store.UnreadInbox(inbox, present).Count != 0) throw new Exception("badge after opening");
    File.WriteAllBytes(receiving, data.ToArray());
    File.SetLastWriteTimeUtc(receiving, receivedAt.AddSeconds(2));
    present.Clear();
    store.Capture(inbox, default, present);
    var complete = store.Entries(inbox).Single();
    if (!present.SetEquals([complete.Key]) || !store.Load(complete.Key).Read ||
        !store.Bytes(complete.Key).SequenceEqual(data.ToArray())) throw new Exception("completed receipt");
}
using (var store = new FaxStore(records))
{
    var present = new HashSet<string>();
    store.Capture(inbox, default, present);
    var complete = store.Entries(inbox).Single();
    if (!present.SetEquals([complete.Key])) throw new Exception("duplicate after restart");
    if (store.UnreadInbox(inbox, present).Count != 0) throw new Exception("read badge after restart");
    store.Save(complete.Key, new Fax());
    if (!store.UnreadInbox(inbox, present).SetEquals([complete.Key])) throw new Exception("unread badge after restart");
    File.Delete(receiving);
    present.Clear();
    store.Capture(inbox, default, present);
    if (present.Count != 0 || store.Entries(inbox).Single() != complete) throw new Exception("backup-only transition");
    if (store.UnreadInbox(inbox, present).Count != 0) throw new Exception("badge after external deletion");
    store.Remove(complete.Key);
    if (store.Count() != 0) throw new Exception("one delete");
}
Console.WriteLine("PASS: partial TIFF, single completed entry, external deletion, unread badge, single backup and cleanup");
using (var store = new FaxStore(records))
{
    File.WriteAllBytes(receiving, data.ToArray());
    store.Capture(inbox, default, session: "rename");
    if (store.Claim("rename") == null) throw new Exception("initial send");
    var finished = Path.Combine(inbox, "finished.tif");
    File.Move(receiving, finished);
    var present = new HashSet<string>();
    store.Capture(inbox, default, present, "rename", false);
    var live = store.Entries(inbox).Single();
    if (live.Path != finished || !present.SetEquals([live.Key]) || store.Claim("rename") != null)
        throw new Exception("renamed receipt");
    File.Delete(finished);
    store.Remove(live.Key);
    if (store.Count() != 0) throw new Exception("renamed cleanup");
}
Console.WriteLine("PASS: renamed TIFF stays one receipt without repeat send");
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
string scope = FaxStore.NewSession();
using (var store = new FaxStore(records))
{
    try { store.Capture(Path.Combine(root, "missing"), default, session: scope); throw new Exception("missing share"); }
    catch (DirectoryNotFoundException) { }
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
foreach (bool senderOn in new[] { false, true })
foreach (bool ocrOn in new[] { false, true })
{
    string file = Path.Combine(inbox, $"mode-{senderOn}-{ocrOn}.tif");
    File.WriteAllBytes(file, data.ToArray());
    string id = Mailbox.Key(new FileInfo(file));
    using var store = new FaxStore(records);
    store.Capture(inbox, default, session: ocrOn ? "ocr" : "", senderSession: senderOn ? "sender" : "");
    if (store.Claim("sender", true) != (senderOn ? id : null)) throw new Exception("sender opt-in");
    if (senderOn)
    {
        store.Save(id, new Fax { IdentifiedSender = "送信元のみ" });
        var detected = store.Load(id);
        if (detected.Sender != "送信元のみ" || detected.Analysis != null) throw new Exception("sender persistence");
        detected.ApplyAnalysis(new("不明", "件名", "中", "本文"));
        if (detected.Sender != "送信元のみ") throw new Exception("known sender lost");
    }
    if (store.Claim("ocr") != (ocrOn ? id : null)) throw new Exception("OCR opt-in");
    var detail = store.Load(id);
    detail.ApplyTitle("仮の件名");
    store.Save(id, detail);
    detail = store.Load(id);
    if (detail.Subject != "仮の件名" || detail.Analysis != null) throw new Exception("title before OCR");
    detail.ApplyAnalysis(new("詳細OCR送信元", "件名", "高", "本文"));
    detail.ApplyTitle("新しい件名");
    store.Save(id, detail);
    if (store.Load(id).Analysis != new Result("詳細OCR送信元", "新しい件名", "高", "本文")) throw new Exception("title after OCR");
    if (store.Load(id).Sender != "詳細OCR送信元" || store.Claim("sender", true) != null || store.Claim("ocr") != null)
        throw new Exception("manual/auto OCR sender");
    File.Delete(file);
    store.Remove(id);
}
Console.WriteLine("PASS: independent automatic settings, manual OCR sender and sender-only persistence");
string namedFax = Path.Combine(inbox, "FAX_平成産業_20261120_115517.tif");
string numberedFax = Path.Combine(inbox, "FAX_0726261730_20261201_195836.tif");
var numberOrigin = FaxOrigin.Parse(numberedFax);
var nameOrigin = FaxOrigin.Parse(namedFax);
if (nameOrigin.Name != "平成産業" || nameOrigin.Number != null || numberOrigin.Number != "0726261730" ||
    FaxOrigin.Parse("FAX_株式会社_西支店_20261120_115517 (2).tiff").Name != "株式会社_西支店" ||
    FaxOrigin.Parse("FAX_非通知_20261120_115517.tif").Name != null ||
    FaxOrigin.Parse("FAX_20261120_115517.tif").Number != null ||
    FaxOrigin.NormalizeNumber("０７２－６２６－１７３０") != numberOrigin.Number ||
    FaxOrigin.NormalizeNumber("+81 (0)72-626-1730") != numberOrigin.Number) throw new Exception("filename parsing");
var facility = new Facility("試験クリニック\n試験医院", "試験 太郎", "03-1111-2222", "03-1111-3333", "自院略称");
var localBook = new AddressBook([], facility);
if (!localBook.IsOwn("院長 試験　太郎 先生") || !localBook.IsOwn("TEL ０３（１１１１）２２２２") ||
    !localBook.IsOwn("FAX 03-1111-3333") || !localBook.IsOwn("医療法人 試験医院 御中") ||
    localBook.Learn(numberOrigin, "自院略称 本院") != null || localBook.Learn(numberOrigin, "不明") != null ||
    localBook.Learn(nameOrigin, "誤判定") != null || localBook.Display(nameOrigin, "誤判定") != "平成産業")
    throw new Exception("facility filter");
File.WriteAllBytes(namedFax, data.ToArray());
File.WriteAllBytes(numberedFax, data.ToArray());
using (var store = new FaxStore(records))
{
    store.SaveBook(store.LoadBook(), localBook);
    store.Capture(inbox, default, session: "detail-test", senderSession: "learn-test");
    var id = Mailbox.Key(new FileInfo(numberedFax));
    if (store.Claim("learn-test", true) != id || store.Claim("learn-test", true) != null)
        throw new Exception("named sender must not be sent");
    var learned = store.SaveWithSender(id, new Fax { IdentifiedSender = "テスト会社" }, numberOrigin, "テスト会社");
    if (!learned.ForNumber(numberOrigin.Number).Single().Automatic || learned.Known(numberOrigin) != "テスト会社" ||
        learned.ForNumber(numberOrigin.Number).Single().Category != "未分類") throw new Exception("automatic contact");
    store.SaveBook(learned, new AddressBook([new Contact(numberOrigin.Number, "修正済み", "広告")], facility));
    var updated = store.SaveWithSender(id, new Fax { Analysis = new("誤判定", "件名", "中", "本文") }, numberOrigin, "誤判定");
    if (updated.Display(numberOrigin, "誤判定") != "修正済み" || updated.ForNumber(numberOrigin.Number).Single().Category != "広告" ||
        store.Claim("detail-test") != Mailbox.Key(new FileInfo(namedFax))) throw new Exception("manual address priority");
}
var repeatFax = Path.Combine(inbox, "FAX_072-626-1730_20261202_195836.tif");
File.WriteAllBytes(repeatFax, data.ToArray());
using (var store = new FaxStore(records))
{
    store.Capture(inbox, default, senderSession: "learn-test");
    if (store.Claim("learn-test", true) != null || store.LoadBook().Own != facility) throw new Exception("known sender after restart");
    var exportBook = Path.Combine(root, "bookcopy");
    store.CopyTo(exportBook);
    using (var copied = new FaxStore(exportBook))
        if (copied.LoadBook().Known(numberOrigin) != "修正済み" || copied.LoadBook().Own != facility) throw new Exception("copy book");
    File.Delete(Path.Combine(exportBook, FaxStore.Filename));
    Directory.Delete(exportBook);
    store.SaveBook(store.LoadBook(), localBook);
    if (store.LoadBook().Contacts.Count != 0) throw new Exception("delete contact");
}
File.Delete(namedFax);
File.Delete(numberedFax);
File.Delete(repeatFax);
Console.WriteLine("PASS: Brother filenames, self filtering, contact learning, overrides, copy, deletion and queue skipping");
string sharedDb = Directory.CreateDirectory(Path.Combine(root, "shared-number")).FullName;
using (var legacyDb = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(sharedDb, FaxStore.Filename)};Pooling=False"))
{
    legacyDb.Open();
    using var setup = legacyDb.CreateCommand();
    setup.CommandText = """
        CREATE TABLE contacts (number TEXT PRIMARY KEY, name TEXT NOT NULL, category TEXT NOT NULL, automatic INTEGER NOT NULL);
        INSERT INTO contacts VALUES('0726261730','第一医院','医療',1);
        """;
    setup.ExecuteNonQuery();
}
var multiBook = new AddressBook([new("0726261730", "第一医院", "医療", true),
    new("0726261730", "送信会社", "広告"), new("0123456789", "別番号", "広告")], facility);
using (var store = new FaxStore(sharedDb))
{
    var migrated = store.LoadBook();
    if (migrated.Contacts.Single() != multiBook.Contacts[0]) throw new Exception("legacy address migration");
    store.SaveBook(migrated, multiBook);
}
using (var store = new FaxStore(sharedDb))
{
    var sharedBook = store.LoadBook();
    if (sharedBook.Known(numberOrigin) != null || sharedBook.Display(numberOrigin, "候補外") != "要確認" ||
        sharedBook.Match(numberOrigin, "送信 会社")?.Category != "広告" || sharedBook.Match(numberOrigin, null) != null ||
        sharedBook.Learn(numberOrigin, "候補外") != null) throw new Exception("shared number ambiguity");
    File.WriteAllBytes(numberedFax, data.ToArray());
    store.Capture(inbox, default, senderSession: "shared");
    if (store.Claim("shared", true) != Mailbox.Key(new FileInfo(numberedFax))) throw new Exception("shared sender queue");
    File.Delete(numberedFax);
    store.SaveBook(sharedBook, new AddressBook(sharedBook.Contacts.Where(c => c.Name != "第一医院"), facility));
    if (store.LoadBook().Known(numberOrigin) != "送信会社") throw new Exception("remove only one contact");
}
File.Delete(Path.Combine(sharedDb, FaxStore.Filename));
Directory.Delete(sharedDb);
Console.WriteLine("PASS: legacy contact migration, multiple contacts per number and independent deletion");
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
    await Gateway.ReadPages(http, "vision", "test", [[1]], default) != "ok") throw new Exception("api");
await Gateway.ReadPages(http, "ollama", "test", [[1]], default, ThinkingMode.OllamaOff);
await Gateway.ReadPages(http, "compat", "test", [[1]], default, ThinkingMode.OpenAiNone);
using var checkTimeout = (config with { TimeoutMinutes = 12 }).Connect();
if (checkTimeout.Timeout != TimeSpan.FromMinutes(12)) throw new Exception("timeout");
Console.WriteLine("PASS: model list, chat completions, thinking modes and timeout");
var senderHandler = new PagesHandler("sender");
using (var client = new HttpClient(senderHandler) { BaseAddress = config.Endpoint() })
{
    var both = config with { Model = "detail", SenderModel = "local", SenderThinking = ThinkingMode.OllamaOff, SendTogether = true };
    string name = await Fax.ReadFirstPage(client, data.ToArray(), both, default, new AiDiagnostics(), AnalysisKind.Sender);
    if (name != "送信会社" || senderHandler.Calls != 1 || senderHandler.Images != 1)
        throw new Exception("sender must only send first page");
}
Console.WriteLine("PASS: sender model, first page only, separate thinking and output limit");
using (var client = new HttpClient(new PagesHandler("shared")) { BaseAddress = config.Endpoint() })
{
    var optionsShared = config with { SenderModel = "local", SenderThinking = ThinkingMode.OllamaOff };
    string name = await Fax.ReadFirstPage(client, data.ToArray(), optionsShared, default, new AiDiagnostics(), AnalysisKind.Sender, multiBook, numberOrigin);
    if (name != "送信会社") throw new Exception("shared number selection");
}
using (var client = new HttpClient(new PagesHandler("conflict")) { BaseAddress = config.Endpoint() })
{
    var conflict = await Fax.Analyze(client, data.ToArray(), config, new Progress<string>(), default, new AiDiagnostics(), multiBook, numberOrigin);
    if (multiBook.Display(numberOrigin, conflict.Sender) != "要確認" || !conflict.Text.EndsWith("本文2"))
        throw new Exception("conflicting sender candidates");
}
Console.WriteLine("PASS: shared number candidate selection, prompt scope and conflicting OCR pages");
using (var client = new HttpClient(new PagesHandler("self")) { BaseAddress = config.Endpoint() })
{
    var both = config with { SenderModel = "local", SenderThinking = ThinkingMode.OllamaOff };
    if (await Fax.ReadFirstPage(client, data.ToArray(), both, default, new AiDiagnostics(), AnalysisKind.Sender, localBook) != "不明")
        throw new Exception("self contact in API response");
}
var titleHandler = new PagesHandler("title");
using (var client = new HttpClient(titleHandler) { BaseAddress = config.Endpoint() })
{
    var both = config with { Model = "detail", SenderModel = "local", SenderThinking = ThinkingMode.OllamaOff, SendTogether = true };
    string title = await Fax.ReadFirstPage(client, data.ToArray(), both, default, new AiDiagnostics(), AnalysisKind.Title);
    if (title != "発注依頼" || titleHandler.Calls != 1 || titleHandler.Images != 1) throw new Exception("title request");
}
Console.WriteLine("PASS: AI title, one page, persistence and existing OCR preserved");

foreach (var mode in new[] { "split", "batch", "error", "missing", "length" })
{
    var handler = new PagesHandler(mode);
    using var client = new HttpClient(handler) { BaseAddress = config.Endpoint() };
    var sendOptions = config with { SendTogether = mode is "batch" or "missing", Model = "gemma4:12b", Thinking = ThinkingMode.OllamaOff, Secret = "SECRET_TEST" };
    var diagnostics = new AiDiagnostics();
    try
    {
        var analysis = await Fax.Analyze(client, data.ToArray(), sendOptions, new Progress<string>(), default, diagnostics);
        if (mode is "error" or "missing" or "length" || analysis.Sender != "送信元" || analysis.Subject != "先頭" ||
            !analysis.Text.Contains("品名\t数量\r\nA\t3個\r\nA\t3個") ||
            analysis.Priority != "高" || !analysis.Text.Contains("【2】次頁") || !analysis.Text.EndsWith("本文2"))
            throw new Exception("combined analysis");
    }
    catch (InvalidDataException ex) when (mode == "error" && ex.Message.Contains("2 / 2") && ex.Message.Contains("500"))
    {
        string report = diagnostics.Report(sendOptions, true, ex);
        if (!report.Contains("HTTP 500") || !report.Contains("自動") || !report.Contains("入力 取得不可") ||
            !report.Contains("本文の文字数　取得不可") || report.Contains("SECRET_TEST")) throw new Exception("HTTP diagnostics");
    }
    catch (InvalidDataException ex) when (mode == "length" && ex.Message.Contains("出力上限"))
    {
        string report = diagnostics.Report(sendOptions, false, ex);
        string[] expected = ["2 / 2", "HTTP 200", "gemma4:12b", "think=false", "思考情報　あり", "finish_reason=length",
            "入力 1400", "出力 4096", "合計 5496", "推論 2100", "800×1100", "11 文字単位で 100 回連続"];
        if (expected.Any(s => !report.Contains(s)) || report.Contains("SECRET_TEST") || report.Contains("data:image"))
            throw new Exception("length diagnostics");
        string logs = Directory.CreateTempSubdirectory("AiFaxLogs").FullName;
        string file = Path.Combine(logs, Path.GetFileName(AiDiagnostics.LogPath));
        if (!AiDiagnostics.TrySave(report, logs) || !File.ReadAllText(file).Contains(report)) throw new Exception("write diagnostics");
        File.Delete(file);
        Directory.Delete(logs);
    }
    catch (InvalidDataException ex) when (mode == "missing" && ex.Message.Contains("1 ページ分")) { }
    if (handler.Calls != (sendOptions.SendTogether ? 1 : 2) || handler.Images != 2)
        throw new Exception("unexpected request count");
}
Console.WriteLine("PASS: split, batch, page order, incomplete batch, HTTP and length diagnostics, log privacy");
foreach (var (unit, kind) in new[] { (@"\t", "タブ"), (@"\n", "改行"), ("| ", "罫線・区切り記号"), ("私信", "その他") })
{
    var diag = new AiDiagnostics();
    string content = new string('X', 129) + string.Concat(Enumerable.Repeat(unit, 4058));
    diag.ReadResponse(JsonSerializer.SerializeToElement(new { choices = new[] { new { finish_reason = "length", message = new { content } } } }));
    string report = diag.Report(config, false, new InvalidDataException());
    if (!report.Contains($"2 文字単位で 4058 回連続（{kind}）") || report.Contains("私信")) throw new Exception("repeat classification");
}
Console.WriteLine("PASS: table rows, repeated separators, private content excluded");

var ui = new Thread(() =>
{
    using var addressForm = (Form)Activator.CreateInstance(typeof(Form1).Assembly.GetType("AiFAX.AddressBookForm"),
        "unused", multiBook, null, null);
    addressForm.PerformLayout();
    var tabs = addressForm.Controls.OfType<TabControl>().Single();
    var grid = tabs.TabPages[0].Controls.OfType<DataGridView>().Single();
    if (tabs.TabCount != 2 || grid.Rows.Count != 3)
        throw new Exception("address book layout");
    addressForm.Opacity = 0;
    addressForm.ShowInTaskbar = false;
    addressForm.Show();
    grid.DataError += (_, e) => e.ThrowException = true;
    grid.CurrentCell = grid.Rows[0].Cells[2];
    grid.BeginEdit(true);
    var combo = (ComboBox)grid.EditingControl;
    if (combo.DropDownStyle != ComboBoxStyle.DropDown || combo.Items.Cast<string>().Count(v => v == "広告") != 1)
        throw new Exception("distinct categories");
    combo.Text = "新規分類";
    grid.NotifyCurrentCellDirty(true);
    if (!grid.EndEdit() || (string)grid.Rows[0].Cells[2].Value != "新規分類") throw new Exception("free text category");
    grid.CurrentCell = grid.Rows[1].Cells[2];
    grid.BeginEdit(true);
    var secondCombo = (ComboBox)grid.EditingControl;
    secondCombo.SelectedItem = "新規分類";
    if (!grid.EndEdit() || (string)grid.Rows[1].Cells[2].Value != "新規分類") throw new Exception("reuse new category");
    addressForm.Close();
    Console.WriteLine("PASS: category dropdown, free text and reuse");
    var legacySettings = JsonSerializer.Deserialize<Settings>("""{"Model":"legacy","AutoSession":"active"}""");
    using var preferences = (Form)Activator.CreateInstance(typeof(Form1).Assembly.GetType("AiFAX.Preferences"), legacySettings);
    var checks = preferences.Controls.OfType<CheckBox>().OrderBy(c => c.Top).ToArray();
    var selectors = preferences.Controls.OfType<ComboBox>().Where(c => c.DropDownStyle == ComboBoxStyle.DropDown).OrderBy(c => c.Top).ToArray();
    if (checks.Length != 2 || checks[0].Checked || !checks[1].Checked || selectors.Length != 2 ||
        selectors[0].Text != "" || selectors[1].Text != "legacy") throw new Exception("legacy automatic OCR settings");
    Console.WriteLine("PASS: two model selectors and automatic checkboxes, legacy settings");
    var cache = Directory.CreateTempSubdirectory("AiFaxModelCache").FullName;
    var offlineConfig = new Settings
    {
        Folder = @"\\offline.invalid\fax\inbox", ArchiveFolder = @"\\offline.invalid\fax\archive",
        DataFolder = @"\\offline.invalid\fax\data", Model = "custom", SenderModel = "local",
        Thinking = ThinkingMode.OpenAiNone, SenderThinking = ThinkingMode.OllamaOff
    };
    Gateway.SaveModels(offlineConfig, ["old", "local"], cache);
    if (!Gateway.LoadModels(offlineConfig, cache).SequenceEqual(["old", "local"])) throw new Exception("model cache");
    Gateway.SaveModels(offlineConfig, ["local", "new"], cache);
    if (Gateway.LoadModels(offlineConfig with { Port = 4444 }, cache).Length != 0) throw new Exception("server cache isolation");
    using (var offlineDialog = (Form)Activator.CreateInstance(preferences.GetType(), offlineConfig, cache))
    {
        var boxes = offlineDialog.Controls.OfType<ComboBox>().Where(c => c.DropDownStyle == ComboBoxStyle.DropDown).ToArray();
        if (boxes.Length != 2 || boxes.Any(c => !c.Items.Cast<string>().SequenceEqual(["local", "new"])))
            throw new Exception("model cache refresh");
        var save = offlineDialog.Controls.OfType<Button>().Single(b => b.Text == "保存");
        typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(save, [EventArgs.Empty]);
        var savedSettings = Fax.Load<Settings>("settings.json", cache);
        if (savedSettings.Folder != offlineConfig.Folder || savedSettings.ArchiveFolder != offlineConfig.ArchiveFolder ||
            savedSettings.DataFolder != offlineConfig.DataFolder || savedSettings.Model != "custom" || savedSettings.SenderModel != "local" ||
            savedSettings.Thinking != ThinkingMode.OpenAiNone || savedSettings.SenderThinking != ThinkingMode.OllamaOff)
            throw new Exception("offline settings save");
    }
    foreach (var file in Directory.GetFiles(cache, "*.json")) File.Delete(file);
    Directory.Delete(cache);
    Console.WriteLine("PASS: offline UNC settings save and model cache replacement for both selectors");
    using var page = new Bitmap(800, 1100);
    using var editor = (Form)Activator.CreateInstance(typeof(Form1).Assembly.GetType("AiFAX.Editor"), page, 0, new List<Mark>());
    editor.PerformLayout();
    var paper = editor.Controls.OfType<Panel>().Single().Controls.OfType<PictureBox>().Single();
    var box = paper.Controls.OfType<TextBox>().Single();
    var marks = (List<Mark>)editor.GetType().GetProperty("Marks").GetValue(editor);
    void ClickTool(string label) => editor.Controls.OfType<ToolStrip>().SelectMany(t => t.Items.Cast<ToolStripItem>())
        .Single(i => i.Text == label).PerformClick();
    void Mouse(string action, int x, int y) => typeof(Control).GetMethod("OnMouse" + action,
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        .Invoke(paper, [new MouseEventArgs(MouseButtons.Left, 1, x, y, 0)]);
    ClickTool("－");
    ClickTool("文字");
    Mouse("Down", 40, 80);
    Mouse("Up", 40, 80);
    int initialHeight = box.Height;
    box.Text = "確認済み\r\n担当者";
    if (box.Height <= initialHeight || marks.Single().FrameWidth <= 0) throw new Exception("text frame");
    var original = marks.Single();
    int left = box.Left - 3;
    Mouse("Down", left, 80);
    Mouse("Move", left + 30, 120);
    Mouse("Up", left + 30, 120);
    if (marks.Single().Points[0].X <= original.Points[0].X) throw new Exception("drag");
    ClickTool("元に戻す");
    if (marks.Single() != original) throw new Exception("undo drag");
    Mouse("Down", 50, 80);
    Mouse("Up", 50, 80);
    box.Text = "再編集";
    Mouse("Down", 50, 200);
    Mouse("Up", 50, 200);
    ClickTool("保存");
    var saved = JsonSerializer.Deserialize<List<Mark>>(JsonSerializer.Serialize(marks)).Single();
    if (saved.Text != "再編集" || saved.FrameWidth != original.FrameWidth) throw new Exception("edit/save");
    using (var g = Graphics.FromImage(page))
    {
        saved.Paint(g);
        if ((saved with { Text = new string('字', 60) }).TextBounds(g).Height <= saved.TextBounds(g).Height)
            throw new Exception("wrap");
    }
    Console.WriteLine("PASS: text frame, move, undo, edit, empty frame, save and wrap");
    using var form = new Form1();
    form.PerformLayout();
    var split = form.Controls.OfType<SplitContainer>().Single();
    var version = typeof(Form1).Assembly.GetName().Version;
    var caption = $"AiFAX  v{version.ToString(version.Revision > 0 ? 4 : 3)}";
    if (!form.Text.StartsWith(caption) || !form.Text.EndsWith("受信トレイ")) throw new Exception("version");
    var selector = split.Panel1.Controls.OfType<ToolStrip>().Single().Items.OfType<ToolStripComboBox>().Single();
    var titleAction = split.Panel1.Controls.OfType<ListView>().Single().ContextMenuStrip.Items.Cast<ToolStripItem>().Single(i => i.Text == "AIタイトル取得");
    if (!titleAction.Available) throw new Exception("inbox title action");
    selector.SelectedIndex = 1;
    if (titleAction.Available) throw new Exception("archive title action");
    if (!form.Text.StartsWith(caption) || !form.Text.EndsWith("アーカイブ")) throw new Exception("archive version");
    Console.WriteLine("PASS: " + form.Text);
    var list = split.Panel1.Controls.OfType<ListView>().Single();
    var style = typeof(Form1).GetMethod("ApplyReadStyle", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
    var testRow = new ListViewItem(new[] { "日時", "高", "送信元", "件名" }) { ForeColor = Color.Firebrick };
    foreach (bool backupOnly in new[] { true, false })
    foreach (bool read in new[] { false, true })
    {
        style.Invoke(null, [testRow, read, backupOnly]);
        if (testRow.Font.Bold != !read || testRow.Font.Strikeout != backupOnly || !testRow.UseItemStyleForSubItems ||
            testRow.BackColor != (read ? Color.White : Color.AliceBlue) || testRow.ForeColor != Color.Firebrick)
            throw new Exception("inbox read/backup style");
    }
    Console.WriteLine("PASS: unread, read and backup-only font transitions");
    if (list.ContextMenuStrip.Items.Count < 7 || split.Orientation != Orientation.Vertical) throw new Exception("layout");
    var toolbar = form.Controls.OfType<ToolStrip>().Single(t => t.Dock == DockStyle.Top);
    if (!toolbar.Items.Cast<ToolStripItem>().Any(i => i.Text == "左に90度回転") ||
        !list.ContextMenuStrip.Items.Cast<ToolStripItem>().Any(i => i.Text == "左に90度回転"))
        throw new Exception("rotate actions");
    if (toolbar.Items.Cast<ToolStripItem>().Last().Alignment != ToolStripItemAlignment.Right) throw new Exception("settings");
    Console.WriteLine("PASS: main form, layout, menu");
});
ui.SetApartmentState(ApartmentState.STA);
ui.Start();
ui.Join();

sealed class ReceiptClock : TimeProvider
{
    long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => ticks;
    public void Advance(int seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
}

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

sealed class PagesHandler(string mode) : HttpMessageHandler
{
    public int Calls, Images;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
        var parts = body.RootElement.GetProperty("messages")[1].GetProperty("content");
        bool batch = mode is "batch" or "missing";
        if (parts.GetArrayLength() != (batch ? 3 : 2)) throw new Exception("image count");
        foreach (var part in parts.EnumerateArray().Skip(1))
        {
            string url = part.GetProperty("image_url").GetProperty("url").GetString();
            using var stream = new MemoryStream(Convert.FromBase64String(url.Split(',')[1]));
            using var bitmap = new Bitmap(stream);
            if (bitmap.GetPixel(50, 50).R != (Images++ == 0 ? 255 : 0)) throw new Exception("page order");
        }
        if (mode == "error" && Calls == 2) return new(System.Net.HttpStatusCode.InternalServerError);
        if (mode is "sender" or "title" or "self" or "shared")
        {
            var root = body.RootElement;
            if (root.GetProperty("model").GetString() != "local" || root.GetProperty("think").GetBoolean() ||
                root.GetProperty("max_tokens").GetInt32() != 128) throw new Exception("sender model options");
            string field = mode == "title" ? "Subject" : "Sender";
            if (mode == "shared")
            {
                var instruction = root.GetProperty("messages")[0].GetProperty("content").GetString();
                if (!instruction.Contains("第一医院") || !instruction.Contains("送信会社") || instruction.Contains("別番号") ||
                    instruction.Contains("広告") || instruction.Contains("試験医院")) throw new Exception("candidate scope");
            }
            if (mode == "self")
            {
                if (root.GetProperty("messages")[0].GetProperty("content").GetString().Contains("試験医院"))
                    throw new Exception("own data sent");
                return new() { Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[] {
                    new { message = new { content = """{"Sender":"宛先候補","SenderContact":"03-1111-3333"}""" } } } }) };
            }
            if (!root.GetProperty("messages")[0].GetProperty("content").GetString().Contains(field)) throw new Exception("prompt field");
            return new() { Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[] {
                new { message = new { content = mode == "title" ? """{"Subject":"発注依頼"}""" : """{"Sender":"送信会社"}""" } } } }) };
        }
        if (mode == "length" && Calls == 2) return new() { Content = new StringContent("""
            {"choices":[{"finish_reason":"length","message":{"content":"REPEATED_ROW","reasoning_content":"SECRET_TEST"}}],
             "usage":{"prompt_tokens":1400,"completion_tokens":4096,"total_tokens":5496,"completion_tokens_details":{"reasoning_tokens":2100}}}
            """.Replace("REPEATED_ROW", string.Concat(Enumerable.Repeat("SECRET_TEST", 100)))) };
        string prompt = body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
        if (!prompt.Contains("全文。改行を保持") || prompt.Contains("項目名：値")) throw new Exception("full transcript prompt");
        Result[] pages = [new("", "先頭", "低", "品名\t数量\nA\t3個\nA\t3個"),
            new Result("送信元", "次頁", "高", "本文2")];
        if (mode == "conflict")
        {
            if (!prompt.Contains("第一医院") || !prompt.Contains("送信会社")) throw new Exception("missing OCR candidates");
            pages[0] = pages[0] with { Sender = "第一医院" };
            pages[1] = pages[1] with { Sender = "送信会社" };
        }
        string content = batch ? JsonSerializer.Serialize(mode == "missing" ? pages[..1] : pages)
            : JsonSerializer.Serialize(pages[Calls - 1]);
        return new() { Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[] { new { message = new { content } } } }) };
    }
}
