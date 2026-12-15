using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicroManager;

internal sealed record Profile(int Version, string Name, Dictionary<string, string[]> Bindings)
{
    public const string DefaultName = "標準";
    public static Profile New(string name) => new(1, name, Micro.Defaults());
    public Profile Copy() => this with { Bindings = Bindings.ToDictionary(x => x.Key, x => x.Value.ToArray()) };
    public bool SameAs(Profile other) => Name == other.Name && Micro.Buttons.All(
        b => Bindings[b.Id].SequenceEqual(other.Bindings[b.Id]));

    public static bool ValidName(string? value) => value is { Length: > 0 and <= 60 }
        && value.Trim() == value && !value.Any(char.IsControl);

    public void Validate()
    {
        if (Version != 1 || !ValidName(Name))
            throw new InvalidDataException("プロファイル名またはバージョンを確認してください。");
        if (Bindings == null || Bindings.Count != 16)
            throw new InvalidDataException("16ボタン分の割り当てが必要です。");
        foreach (var b in Micro.Buttons)
        {
            if (!Bindings.TryGetValue(b.Id, out var keys) || keys == null || keys.Length > 4 ||
                keys.Distinct().Count() != keys.Length || keys.Any(k => k == null || !KeyboardMap.Supports(k)))
                throw new InvalidDataException($"{b.Label} の割り当てを確認してください。異なるキーを4個まで指定できます。");
        }
    }
}

internal sealed class Slot(string file, Profile baseline, bool isNew)
{
    public string FileName { get; } = file;
    public string DisplayName { get; set; } = baseline.Name;
    public Profile Original { get; private set; } = baseline;
    public Profile Draft { get; private set; } = baseline.Copy();
    public bool IsNew { get; private set; } = isNew;
    public bool Dirty => IsNew || !Draft.SameAs(Original);
    public bool Changed(string id) => !Draft.Bindings[id].SequenceEqual(Original.Bindings[id]);
    public void Undo(string id) => Draft.Bindings[id] = Original.Bindings[id].ToArray();
    public void Discard() => Draft = Original.Copy();
    public void Reset() => Draft = Profile.New(Draft.Name);
    public void Rename(string name)
    {
        DisplayName = name;
        Original = Original with { Name = name };
        Draft = Draft with { Name = name };
    }
    public void MarkSaved()
    {
        Original = Draft.Copy();
        IsNew = false;
    }

    public static Slot Create(Profile data) => new($"profile-{Guid.NewGuid():N}.json", data, true);
}

internal sealed class Preferences
{
    public string Theme { get; set; } = "auto";
    public string Color { get; set; } = "#197998";
    public string Selected { get; set; } = "";
    public string[] Order { get; set; } = [];
}

internal sealed class ProfileStore(string root)
{
    public string Folder { get; } = Path.Combine(root, "profiles");
    readonly string settingsPath = Path.Combine(root, "settings.json");
    const int Limit = 65536;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    public static Profile Read(string file)
    {
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length > Limit) throw new InvalidDataException("ファイルが64 KiBを超えています。");
            var profile = JsonSerializer.Deserialize<Profile>(input, Json) ?? throw new InvalidDataException("空のプロファイルです。");
            profile.Validate();
            return profile;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"{Path.GetFileName(file)} を読み込めません。\n" +
                (e is JsonException j ? $"JSON の形式を確認してください。{j.Path}" : e.Message), e);
        }
    }

    public Preferences LoadSettings()
    {
        if (!File.Exists(settingsPath)) return new();
        var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(settingsPath), Json);
        if (p == null || p.Theme is not ("auto" or "light" or "dark") ||
            p.Color.Length != 7 || p.Color[0] != '#' || !p.Color.Skip(1).All(Uri.IsHexDigit))
            throw new InvalidDataException("外観設定を読み込めません。");
        return p;
    }

    public void SaveSettings(Preferences settings) =>
        WriteAtomic(settingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, Json), true);

    // 起動時は問題のあるファイルを報告し、読み込めたプロファイルを残す。手動の再読み込みは全件成功が条件。
    public List<Slot> Load(string[] order, string? selected = null, Action<string>? reportError = null)
    {
        int Rank(string file)
        {
            int i = Array.FindIndex(order, x => string.Equals(x, file, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? int.MaxValue : i;
        }

        Directory.CreateDirectory(Folder);
        var profiles = new List<Slot>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 同じ「標準」が複数あれば、前回選択したファイル、保存順、ファイル名の順で優先する。
        var files = Directory.EnumerateFiles(Folder, "*.json")
            .OrderBy(path => Path.GetFileName(path) == selected ? -1 : Rank(Path.GetFileName(path)))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            try
            {
                var data = Read(path);
                if (!names.Add(data.Name))
                {
                    if (data.Name != Profile.DefaultName)
                        throw new InvalidDataException($"{Path.GetFileName(path)} の名前「{data.Name}」が重複しています。");
                    if (profiles.Any(s => s.Original.SameAs(data))) continue;
                }
                profiles.Add(new Slot(Path.GetFileName(path), data, false));
            }
            catch (Exception e) when (reportError != null && e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                reportError(e.Message);
            }
        }
        return profiles.OrderBy(s => Rank(s.FileName))
            .ThenBy(s => s.Original.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    string CheckedPath(Slot slot)
    {
        var path = Path.Combine(Folder, slot.FileName);
        if (!slot.IsNew && (!File.Exists(path) || !Read(path).SameAs(slot.Original)))
            throw new IOException("保存先の内容が外部で変更されました。フォルダーを再読み込みしてください。");
        return path;
    }

    public void Save(Slot slot)
    {
        if (slot.IsNew && slot.Draft.Name == Profile.DefaultName && Load([]).Any(s => s.Original.Name == Profile.DefaultName))
            throw new IOException("「標準」はすでに保存されています。フォルダーを再読み込みしてください。");
        SaveProfile(CheckedPath(slot), slot.Draft, !slot.IsNew);
        slot.MarkSaved();
    }

    public void Rename(Slot slot, string name)
    {
        if (!Profile.ValidName(name)) throw new InvalidDataException("プロファイル名を確認してください。");
        // 編集中のキーを巻き込まず、保存済みの名前だけを更新する。
        if (!slot.IsNew) SaveProfile(CheckedPath(slot), slot.Original with { Name = name }, true);
        slot.Rename(name);
    }

    public void Delete(Slot slot)
    {
        if (!slot.IsNew) File.Delete(CheckedPath(slot));
    }

    public static void SaveProfile(string file, Profile p, bool overwrite)
    {
        p.Validate();
        WriteAtomic(file, JsonSerializer.SerializeToUtf8Bytes(p, Json), overwrite);
    }

    static void WriteAtomic(string path, byte[] data, bool overwrite)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }

    public string Backup(byte[] data)
    {
        if (data.Length != MicroProtocol.Size) throw new InvalidDataException("バックアップのサイズが不正です。");
        string file = Path.Combine(root, "backups", $"micro-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}.bin");
        WriteAtomic(file, data, false);
        return file;
    }
}
