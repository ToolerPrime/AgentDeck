using System.IO;
using System.Net;
using System.Text.Json;

namespace AgentDeck;

// What one message looks like on the phone and what can be done with it: the same parts and actions the PC shows under a message.
public partial class MainWindow
{
    private const int PhoneFileMax = 50 * 1024 * 1024, PhoneUploadMax = 20 * 1024 * 1024;

    /// <summary>The question card a reply holds, or null when the block is not one.</summary>
    internal static Question? ReadQuestion(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var options = root.TryGetProperty("options", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(x => x.Length > 0).Take(6).ToArray() : [];
            return new(root.GetProperty("question").GetString() ?? "", options, root.TryGetProperty("multi", out var multi) && multi.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>A reply split the way the PC's chat shows it: words, thinking, cards and a question, never the raw blocks.</summary>
    internal static (string Text, string Thinking, RichCard[] Cards, Question? Question) PhoneReply(string raw)
    {
        raw = WorkspaceSession.DisplayReply(raw);
        var thinking = TextSafety.Thinking(raw);
        if (ReadPlan(raw) is { } plan) return ("Plan:\n" + string.Join("\n", plan.Select((t, i) => $"{i + 1}. {t.Title}")), thinking, [], null);
        var text = TaskBlocks().Replace(VisibleReply(MemoryBlocks().Replace(TextSafety.Answer(raw), "")), "");
        var cards = new List<RichCard>();
        text = CardBlocks().Replace(text, m => { var found = ReadCards(m.Groups[1].Value); cards.AddRange(found); return found.Length == 0 ? m.Value : ""; });
        Question? question = null;
        text = Questions().Replace(text, m => { if (ReadQuestion(m.Groups[1].Value) is not { } q) return m.Value; question = q; return ""; }).TrimEnd();
        if (question is null && PlainChoices(text) is { } plain) (question, text) = plain;
        return (text, thinking, [.. cards], question);
    }

    private static string PhoneKey(Entry e) => e.Id ?? e.At?.UtcTicks.ToString() ?? "";
    // Only what the PC itself shows on this message: its attachments and the files the reply hands over.
    private static (string Name, string Path)[] PhoneFiles(Entry e) => [.. (e.Attachments ?? []).Select(a => (a.Name, a.Path))
        .Concat(e.Author == "You" ? [] : HandedFiles(e.Text).Select(f => (Path.GetFileName(f), f)))];
    // SVG and HTML stay downloads: opened in the page's own address they could run as part of it.
    private static string? PhoneImage(string name) => Path.GetExtension(name).ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => null };

    private object PhoneEntry(Entry e, bool open)
    {
        var mine = e.Author == "You";
        var (text, thinking, cards, question) = mine ? (e.Answer ? AnswerOf(e.Text) ?? e.Text : e.Text, "", [], null) : PhoneReply(e.Text);
        return new
        {
            key = PhoneKey(e), author = e.Author, text = Cap(text, 20000), thinking = Cap(thinking, 20000), at = e.At, answer = e.Answer, pinned = e.Pinned, rating = e.Rating, canRate = e.Route is not null,
            files = PhoneFiles(e).Select(f => new { name = f.Name, image = PhoneImage(f.Name) is not null }),
            question = question is null ? null : new { text = question.Text, options = question.Options, multi = question.Multi, open },
            cards = cards.Select(c => new { kind = c.Kind, title = c.Title, subtitle = c.Subtitle, price = c.Price, rating = c.Rating, reviews = c.Reviews, url = c.Url, total = c.Total,
                fields = c.Fields.Select(f => new[] { f.Label, f.Value }), items = c.Items.Select(i => new[] { i.Qty is { } q ? $"{q} × {i.Name}" : i.Name, i.Price ?? "" }) }),
        };
    }

    private object[] PhoneMessages(string chat, bool busy)
    {
        var shown = PhoneEntries(chat).TakeLast(60).ToArray();
        return [.. shown.Select((e, i) => PhoneEntry(e, !busy && i == shown.Length - 1))];
    }

    /// <summary>Pins or rates one message, as the buttons under it on the PC do. Returns why it could not, or "".</summary>
    internal string PhoneMark(string? id, string? key, string? action, string? why)
    {
        if (PhoneChat(id) is not { } chat || string.IsNullOrEmpty(key)) return "That chat is no longer on your PC.";
        var list = PhoneEntries(chat.Id);
        var at = list.FindLastIndex(e => PhoneKey(e) == key);
        if (at < 0) return "That message is no longer in the chat.";
        var entry = list[at];
        if (action == "pin") entry = entry with { Pinned = !entry.Pinned };
        else if (action is "good" or "bad" && entry.Route is { } route)
        {
            var rating = action == "good" ? 1 : -1;
            entry = entry with { Rating = entry.Rating == rating ? 0 : rating };
            RateRoute(route, entry.Rating, rating < 0 ? Cap((why ?? "").Trim(), 500) : null);
        }
        else return "That is not available for this message.";
        list[at] = entry;
        if (project?.Id == chat.Id && ReferenceEquals(list, entries)) { SaveEntries(); RenderAll(); }
        else store.Save($"entries:{chat.Id}", list);
        return "";
    }

    /// <summary>Answers the question card at the end of a chat, exactly as picking it on the PC does.</summary>
    private async Task<string> PhoneReplyToQuestionAsync(string? id, string answer)
    {
        if (answer.Trim() is not { Length: > 0 } said) return "Pick or type an answer first.";
        if (PhoneChat(id) is not { } chat) return "That chat is no longer on your PC.";
        if (live.ContainsKey(chat.Id)) return "This chat is still working. Stop it or wait for it to finish.";
        if (PhoneEntries(chat.Id).LastOrDefault() is not { Author: not "You" } last || PhoneReply(last.Text).Question is not { } question) return "This was already answered.";
        if (PhoneOpen(chat.Id) is { Length: > 0 } why) return why;
        if (activeRun is not null || preparing || routineRunning || busyQuick) return "AgentDeck is busy with another task. Try again when it finishes.";
        var before = PhoneEntries(chat.Id).Count;
        bool Taken() => PhoneEntries(chat.Id).Count > before;
        FromPhone.Value = true;
        var run = AnswerQuestionAsync(question.Text, said, false);
        FromPhone.Value = false;
        while (!run.IsCompleted && !Taken()) await Task.Delay(100);
        if (Taken()) return "";
        return run.IsFaulted ? "Could not send: " + ShortError(run.Exception!.GetBaseException()) : ComposerStatus.Text is { Length: > 0 } status ? status : "The answer was not sent.";
    }

    /// <summary>Saves photos and files sent from the phone where the PC keeps attachments.</summary>
    private List<Attachment> PhoneUploads(JsonElement body)
    {
        var added = new List<Attachment>();
        if (!body.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return added;
        foreach (var file in files.EnumerateArray().Take(6))
        {
            var name = string.Concat(Path.GetFileName(file.GetProperty("name").GetString() ?? "").Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
            if (name.Length == 0) name = "file";
            if (name.Length > 80) name = name[..60] + (Path.GetExtension(name) is { Length: <= 10 } kind ? kind : "");
            var folder = Directory.CreateTempSubdirectory("agentdeck-phone");
            try
            {
                var path = Path.Combine(folder.FullName, name);
                File.WriteAllBytes(path, Convert.FromBase64String(file.GetProperty("data").GetString() ?? ""));
                added.Add(Media.Import(path, data));
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException or IOException or ArgumentException or System.Runtime.InteropServices.COMException) { throw new InvalidOperationException($"{name} could not be read."); }
            finally { try { folder.Delete(true); } catch (IOException) { } }
        }
        return added;
    }

    private (byte[] Body, string Type) PhoneFile(HttpListenerRequest request, HttpListenerResponse response)
    {
        var q = request.QueryString;
        var file = Dispatcher.Invoke(() => PhoneChat(q["chat"]) is { } chat && PhoneEntries(chat.Id).LastOrDefault(e => PhoneKey(e) == q["entry"]) is { } entry &&
            int.TryParse(q["n"], out var n) && PhoneFiles(entry).ElementAtOrDefault(n) is { Path: not null } found ? found : default);
        if (file.Path is null || new FileInfo(file.Path) is not { Exists: true, Length: <= PhoneFileMax }) throw new InvalidOperationException("Not available.");
        var image = PhoneImage(file.Name);
        response.Headers["Content-Disposition"] = $"{(image is null ? "attachment" : "inline")}; filename*=UTF-8''{Uri.EscapeDataString(file.Name)}";
        return (File.ReadAllBytes(file.Path), image ?? "application/octet-stream");
    }

    private string PhoneChoice(Project chat) => project?.Id == chat.Id && AgentPick.SelectedItem is string shown ? shown
        : store.Load("chat-choice:" + chat.Id, "") is { Length: > 0 } saved ? saved
        : chat.Agents is [var only] && agentProfiles.FirstOrDefault(a => a.Id == only) is { } agent ? agent.Name : AgentPick.SelectedItem as string ?? SmartRouting; // a chat with no choice of its own keeps the one in use

    private IEnumerable<(string Provider, ModelOption[] Options)> PhoneModels() =>
        LlmProviders().Select(p => (p, ModelOptions(p).Where(o => o.Unavailable is null && o.Choice.Length > 0).ToArray())).Where(p => p.Item2.Length > 0);

    private string PhoneModelsPage() => JsonSerializer.Serialize(new { current = AgentPick.SelectedItem as string ?? SmartRouting,
        groups = PhoneModels().Select(p => new { name = p.Provider, models = p.Options.Select(o => new { value = o.Choice, label = o.Label }) }) });

    /// <summary>Changes who answers in one chat, as the picker under the PC's composer does. Returns why it could not, or "".</summary>
    internal string PhoneChoose(string? id, string? choice)
    {
        if (PhoneChat(id) is not { } chat) return "That chat is no longer on your PC.";
        if (!string.IsNullOrEmpty(chat.Team)) return "Change the model of a shared chat on your PC.";
        if (choice is null || choice != SmartRouting && !(chat.Agents is [var only] && agentProfiles.Any(a => a.Id == only && a.Name == choice)) && !PhoneModels().Any(p => p.Options.Any(o => o.Choice == choice)))
            return "That model is not available on your PC right now.";
        if (Looser(choice, ProfileFor(PhoneChoice(chat)))) return OnlyStricter;
        if (project?.Id == chat.Id) SelectChoice(choice, open: false);
        else store.Save("chat-choice:" + chat.Id, choice);
        return "";
    }
}
