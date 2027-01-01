using System.Net;
using System.Text.RegularExpressions;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>The fields of a form on a rendered page, sent as a browser sends them: only what is checked and selected, in the page's order.</summary>
internal sealed partial class RenderedForm
{
    private readonly List<(string Name, string Value)> _fields = [];
    private readonly HashSet<(string Name, string Value)> _choices = [];
    private readonly Dictionary<string, string> _unchecked = new(StringComparer.Ordinal);

    public RenderedForm(string page, string marker)
    {
        var form = Forms().Matches(page).Select(m => m.Value).Single(f => f[..f.IndexOf('>')].Contains(marker, StringComparison.Ordinal));
        foreach (Match field in Fields().Matches(form))
        {
            var tag = field.Groups["tag"].Value;
            if (Attribute(tag, "name") is not { } name)
                continue;

            if (field.Groups["text"].Success)
            {
                // The first line break after <textarea> is not part of its value.
                _fields.Add((name, WebUtility.HtmlDecode(Regex.Replace(field.Groups["text"].Value, "^\r?\n", string.Empty))));
            }
            else if (field.Groups["options"].Success)
            {
                var options = Regex.Matches(field.Groups["options"].Value, "<option[^>]*>").Select(o => o.Value).ToList();
                _fields.Add((name, Attribute(options.FirstOrDefault(o => o.Contains(" selected", StringComparison.Ordinal)) ?? options[0], "value")!));
            }
            else if (Attribute(tag, "type") is "radio" && !tag.Contains(" checked", StringComparison.Ordinal))
            {
                _choices.Add((name, Attribute(tag, "value")!));
            }
            else if (Attribute(tag, "type") is "checkbox" && !tag.Contains(" checked", StringComparison.Ordinal))
            {
                _unchecked[name] = Attribute(tag, "value") ?? "on";
            }
            else
            {
                _fields.Add((name, Attribute(tag, "value") ?? string.Empty));
            }
        }
    }

    public string this[string name]
    {
        get => _fields.Single(f => f.Name == name).Value;
        set => _fields[_fields.FindIndex(f => f.Name == name)] = (name, value);
    }

    public bool Has(string name) => _fields.Any(f => f.Name == name);

    public int Count => _fields.Count;

    public void Check(string name)
    {
        Assert.True(_unchecked.Remove(name, out var value), $"{name} is no cleared checkbox of the form.");
        _fields.Add((name, value!));
    }

    /// <summary>Selects a radio button that is on the page and not selected yet.</summary>
    public void Choose(string name, string value)
    {
        Assert.Contains((name, value), _choices);
        _fields.RemoveAll(f => f.Name == name);
        _fields.Add((name, value));
    }

    public void Clear(string name)
    {
        var place = _fields.FindIndex(f => f.Name == name);
        _unchecked[name] = _fields[place].Value;
        _fields.RemoveAt(place);
    }

    /// <summary>The form with the pressed button.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Press(string name, string value) =>
        [.. _fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)), new(name, value)];

    private static string? Attribute(string tag, string name) =>
        Regex.Match(tag, $"\\s{name}=\"([^\"]*)\"") is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;

    [GeneratedRegex("<form[^>]*>.*?</form>", RegexOptions.Singleline)]
    private static partial Regex Forms();

    [GeneratedRegex("(?<tag><input[^>]*>)|(?<tag><textarea[^>]*>)(?<text>.*?)</textarea>|(?<tag><select[^>]*>)(?<options>.*?)</select>", RegexOptions.Singleline)]
    private static partial Regex Fields();
}
