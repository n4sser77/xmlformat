#!/usr/bin/env -S dotnet run
#:property PublishAot=true
#:property LangVersion=latest
#:property Nullable=enable
#:property InvariantGlobalization=true

// xml_format — format XML / .csproj according to the nearest .editorconfig.
//
// Design notes:
//  * Indentation, end-of-line, trailing-whitespace trim and final-newline all come
//    from .editorconfig (indent_style/indent_size/tab_width/end_of_line/
//    trim_trailing_whitespace/insert_final_newline). max_line_length drives the
//    attribute-wrap threshold.
//  * Attributes stay inline until the start tag would exceed max_line_length, then
//    they wrap one-per-line (this is the whole point: never collapse a long element
//    like <WriteLinesToFile ...> onto one unreadable line).
//  * Blank lines that the author put between elements are preserved (collapsed to a
//    single blank). The tool does NOT invent blank lines that aren't in the source.
//  * Jinja-templated files (`{% if %}`) are NOT valid XML and will throw — those must
//    be excluded by the caller. `{{ x }}` inside text/attributes is fine (it's text).
//
// Usage:  dotnet run xml_format.cs -- <file> [--write] [--check]
//   (default: print formatted result to stdout; --write overwrites; --check exits 1 if unformatted)

using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

var rest = args.ToList();
if (rest.Contains("-h") || rest.Contains("--help"))
{
  Console.Error.WriteLine("usage: xml_format <file> [--write] [--check] [--jinja-safe]");
  Console.Error.WriteLine("       xml_format --stdin --stdin-filepath <path> [--jinja-safe]   (editor/conform integration)");
  return 2;
}

bool write = rest.Remove("--write");
bool check = rest.Remove("--check");
bool jinjaSafe = rest.Remove("--jinja-safe");
bool stdin = rest.Remove("--stdin");
string? stdinPath = TakeOption(rest, "--stdin-filepath");
string? file = rest.FirstOrDefault(a => !a.StartsWith('-'));

string content;
string ecPath;
if (stdin)
{
  content = Console.In.ReadToEnd();
  ecPath = stdinPath ?? file ?? Path.Combine(Directory.GetCurrentDirectory(), "stdin.xml");
}
else
{
  if (file is null || !File.Exists(file))
  {
    Console.Error.WriteLine($"error: file not found: {file}");
    return 2;
  }
  content = File.ReadAllText(file);
  ecPath = file;
}
var display = stdin ? (stdinPath ?? "<stdin>") : file!;

// jinja-safe: never touch a file carrying jinja markers ({% %}, {{ }}, {# #}).
// Control-flow ({%…%}) can't be safely reflowed and comparison operators inside jinja
// would be entity-escaped, so leave such files exactly as-is (buffer/file unchanged).
if (jinjaSafe && (content.Contains("{%") || content.Contains("{{") || content.Contains("{#")))
{
  if (check) { Console.Error.WriteLine($"skipped (jinja): {display}"); return 0; }
  if (!stdin && write) return 0;   // leave the file untouched
  Console.Out.Write(content);      // stdout unchanged → editor buffer unchanged
  return 0;
}

string formatted;
try
{
  var settings = EditorConfig.Resolve(ecPath);
  formatted = XmlFormatter.Format(content, settings);
}
catch (XmlException ex)
{
  Console.Error.WriteLine($"error: {display} is not well-formed XML ({ex.Message}).");
  if (stdin) { Console.Out.Write(content); return 0; }   // keep the editor buffer intact
  return 2;
}

if (check)
{
  var same = string.Equals(formatted, content, StringComparison.Ordinal);
  Console.Error.WriteLine(same ? $"formatted: {display}" : $"NEEDS FORMATTING: {display}");
  return same ? 0 : 1;
}

if (!stdin && write)
{
  if (!string.Equals(formatted, content, StringComparison.Ordinal))
    File.WriteAllText(file!, formatted);
  Console.Error.WriteLine($"wrote: {display}");
  return 0;
}

Console.Out.Write(formatted);
return 0;

static string? TakeOption(List<string> args, string name)
{
  var i = args.IndexOf(name);
  if (i < 0 || i + 1 >= args.Count) return null;
  var val = args[i + 1];
  args.RemoveAt(i + 1);
  args.RemoveAt(i);
  return val;
}

// ---------------------------------------------------------------------------

sealed record Settings(
  bool UseTabs,
  int IndentSize,
  int TabWidth,
  string Eol,
  bool TrimTrailingWhitespace,
  bool InsertFinalNewline,
  int MaxLineLength)
{
  public string IndentUnit => UseTabs ? "\t" : new string(' ', IndentSize);
  // visual width of a rendered line (tabs expand to TabWidth for the wrap decision)
  public int VisualWidth(string s)
  {
    int w = 0;
    foreach (var c in s) w += c == '\t' ? TabWidth : 1;
    return w;
  }
}

static class EditorConfig
{
  public static Settings Resolve(string filePath)
  {
    var full = Path.GetFullPath(filePath);
    var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // collect .editorconfig files from the file's dir upward, stopping at root=true
    var files = new List<string>();
    for (var d = Path.GetDirectoryName(full); d is not null; d = Path.GetDirectoryName(d))
    {
      var ec = Path.Combine(d, ".editorconfig");
      if (File.Exists(ec))
      {
        files.Add(ec);
        if (IsRoot(ec)) break;
      }
    }
    files.Reverse(); // farthest first so nearer files override

    foreach (var ec in files)
    {
      var dir = Path.GetDirectoryName(ec)!;
      var rel = Path.GetRelativePath(dir, full).Replace('\\', '/');
      foreach (var (glob, section) in ParseSections(ec))
        if (Matches(glob, rel))
          foreach (var kv in section)
            props[kv.Key] = kv.Value;
    }

    // materialize with sensible tool defaults where editorconfig is silent
    var indentStyle = Get(props, "indent_style", "space");
    var tabWidth = GetInt(props, "tab_width", GetInt(props, "indent_size", 2));
    var indentSizeRaw = Get(props, "indent_size", "2");
    var indentSize = indentSizeRaw.Equals("tab", StringComparison.OrdinalIgnoreCase)
      ? tabWidth
      : (int.TryParse(indentSizeRaw, out var n) ? n : 2);
    var maxLen = Get(props, "max_line_length", "120");

    return new Settings(
      UseTabs: indentStyle.Equals("tab", StringComparison.OrdinalIgnoreCase),
      IndentSize: indentSize,
      TabWidth: tabWidth,
      Eol: Get(props, "end_of_line", "lf").ToLowerInvariant() switch
      {
        "crlf" => "\r\n",
        "cr" => "\r",
        _ => "\n",
      },
      TrimTrailingWhitespace: GetBool(props, "trim_trailing_whitespace", true),
      InsertFinalNewline: GetBool(props, "insert_final_newline", true),
      MaxLineLength: (maxLen.Equals("off", StringComparison.OrdinalIgnoreCase) || !int.TryParse(maxLen, out var m)) ? 120 : m);
  }

  static string Get(Dictionary<string, string> p, string k, string d) => p.TryGetValue(k, out var v) ? v : d;
  static int GetInt(Dictionary<string, string> p, string k, int d) => p.TryGetValue(k, out var v) && int.TryParse(v, out var n) ? n : d;
  static bool GetBool(Dictionary<string, string> p, string k, bool d) => p.TryGetValue(k, out var v) ? v.Equals("true", StringComparison.OrdinalIgnoreCase) : d;

  static bool IsRoot(string ec)
  {
    foreach (var raw in File.ReadLines(ec))
    {
      var line = StripComment(raw).Trim();
      if (line.Length == 0) continue;
      if (line.StartsWith('[')) return false; // reached a section before any root=
      var eq = line.IndexOf('=');
      if (eq > 0 && line[..eq].Trim().Equals("root", StringComparison.OrdinalIgnoreCase))
        return line[(eq + 1)..].Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }
    return false;
  }

  // returns (globPattern, properties) per section, in file order
  static IEnumerable<(string, Dictionary<string, string>)> ParseSections(string ec)
  {
    string? glob = null;
    var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var raw in File.ReadLines(ec))
    {
      var line = StripComment(raw).Trim();
      if (line.Length == 0) continue;
      if (line.StartsWith('[') && line.EndsWith(']'))
      {
        if (glob is not null) yield return (glob, props);
        glob = line[1..^1];
        props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      }
      else if (glob is not null)
      {
        var eq = line.IndexOf('=');
        if (eq > 0) props[line[..eq].Trim()] = line[(eq + 1)..].Trim();
      }
    }
    if (glob is not null) yield return (glob, props);
  }

  static string StripComment(string line)
  {
    var i = line.IndexOfAny(['#', ';']);
    return i < 0 ? line : line[..i];
  }

  // A pattern with no '/' matches by basename in any directory (editorconfig semantics).
  static bool Matches(string glob, string relPath)
  {
    var target = glob.Contains('/') ? relPath : Path.GetFileName(relPath);
    var rx = "^" + GlobToRegex(glob.Contains('/') && glob.StartsWith('/') ? glob[1..] : glob) + "$";
    return Regex.IsMatch(target, rx);
  }

  static string GlobToRegex(string glob)
  {
    var sb = new StringBuilder();
    for (int i = 0; i < glob.Length; i++)
    {
      var c = glob[i];
      switch (c)
      {
        case '*':
          if (i + 1 < glob.Length && glob[i + 1] == '*') { sb.Append(".*"); i++; }
          else sb.Append("[^/]*");
          break;
        case '?': sb.Append("[^/]"); break;
        case '.': case '(': case ')': case '+': case '|': case '^': case '$': case '\\':
          sb.Append('\\').Append(c); break;
        case '[':
          {
            int end = glob.IndexOf(']', i + 1);
            if (end < 0) { sb.Append("\\["); break; }
            var body = glob[(i + 1)..end];
            sb.Append('[').Append(body.StartsWith('!') ? "^" + body[1..] : body).Append(']');
            i = end;
            break;
          }
        case '{':
          {
            int end = FindBraceClose(glob, i);
            if (end < 0) { sb.Append("\\{"); break; }
            var body = glob[(i + 1)..end];
            var rangeMatch = Regex.Match(body, @"^(-?\d+)\.\.(-?\d+)$");
            if (rangeMatch.Success)
            {
              sb.Append("(?:").Append(Regex.Escape(body)).Append(')'); // numeric ranges: match literally (rare in practice)
            }
            else
            {
              sb.Append("(?:");
              var parts = SplitTopLevel(body);
              for (int p = 0; p < parts.Count; p++)
              {
                if (p > 0) sb.Append('|');
                sb.Append(GlobToRegex(parts[p]));
              }
              sb.Append(')');
            }
            i = end;
            break;
          }
        default: sb.Append(Regex.Escape(c.ToString())); break;
      }
    }
    return sb.ToString();
  }

  static int FindBraceClose(string s, int open)
  {
    int depth = 0;
    for (int i = open; i < s.Length; i++)
    {
      if (s[i] == '{') depth++;
      else if (s[i] == '}' && --depth == 0) return i;
    }
    return -1;
  }

  static List<string> SplitTopLevel(string s)
  {
    var parts = new List<string>();
    int depth = 0, start = 0;
    for (int i = 0; i < s.Length; i++)
    {
      if (s[i] == '{') depth++;
      else if (s[i] == '}') depth--;
      else if (s[i] == ',' && depth == 0) { parts.Add(s[start..i]); start = i + 1; }
    }
    parts.Add(s[start..]);
    return parts;
  }
}

static class XmlFormatter
{
  public static string Format(string xml, Settings s)
  {
    var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
    var sb = new StringBuilder();

    if (doc.Declaration is { } decl)
      sb.Append($"<?xml version=\"{decl.Version}\" encoding=\"{decl.Encoding}\"{(string.IsNullOrEmpty(decl.Standalone) ? "" : $" standalone=\"{decl.Standalone}\"")}?>").Append(s.Eol);

    WriteNodes(sb, doc.Nodes(), depth: 0, s, topLevel: true);

    var result = sb.ToString();
    if (s.TrimTrailingWhitespace)
      result = string.Join(s.Eol, result.Split(s.Eol).Select(l => l.TrimEnd()));
    result = result.TrimEnd('\n', '\r', ' ', '\t');
    if (s.InsertFinalNewline) result += s.Eol;
    return result;
  }

  // Writes a sequence of sibling nodes, generating our own indentation and
  // preserving (but never inventing) single blank lines between elements.
  static void WriteNodes(StringBuilder sb, IEnumerable<XNode> nodes, int depth, Settings s, bool topLevel)
  {
    var indent = Repeat(s.IndentUnit, depth);
    bool first = true;
    bool pendingBlank = false;

    foreach (var n in nodes)
    {
      if (n is XText t && string.IsNullOrWhiteSpace(t.Value))
      {
        if (CountNewlines(t.Value) >= 2) pendingBlank = true;
        continue;
      }

      // newline before every node except the very first node of the document;
      // an authored blank line is preserved before any node except that same first one.
      if (!(first && topLevel)) sb.Append(s.Eol);
      if (pendingBlank && !(first && topLevel)) sb.Append(s.Eol);
      pendingBlank = false;
      first = false;

      switch (n)
      {
        case XElement e: WriteElement(sb, e, depth, s); break;
        case XComment c: sb.Append(indent).Append("<!--").Append(c.Value).Append("-->"); break;
        case XProcessingInstruction pi: sb.Append(indent).Append("<?").Append(pi.Target).Append(' ').Append(pi.Data).Append("?>"); break;
        case XText txt: sb.Append(indent).Append(EscapeText(txt.Value.Trim())); break;
      }
    }
  }

  static void WriteElement(StringBuilder sb, XElement e, int depth, Settings s)
  {
    var indent = Repeat(s.IndentUnit, depth);
    var name = e.Name.LocalName;
    var attrs = e.Attributes().Select(a => $"{a.Name.LocalName}=\"{EscapeAttr(a.Value)}\"").ToList();

    // significant children (ignore whitespace-only text)
    var kids = e.Nodes().Where(n => n is not XText tx || !string.IsNullOrWhiteSpace(tx.Value)).ToList();
    bool selfClose = kids.Count == 0;
    bool inlineText = kids.Count == 1 && kids[0] is XText;

    // would the whole start tag fit on one line?
    var oneLine = indent + "<" + name + (attrs.Count > 0 ? " " + string.Join(" ", attrs) : "") + (selfClose ? " />" : ">");
    bool wrap = attrs.Count > 1 && s.VisualWidth(oneLine) > s.MaxLineLength;

    if (!wrap)
    {
      sb.Append(indent).Append('<').Append(name);
      foreach (var a in attrs) sb.Append(' ').Append(a);
      if (selfClose) { sb.Append(" />"); return; }
      if (inlineText) { sb.Append('>').Append(EscapeText(((XText)kids[0]).Value)).Append("</").Append(name).Append('>'); return; }
      sb.Append('>');
    }
    else
    {
      var attrIndent = indent + s.IndentUnit;
      sb.Append(indent).Append('<').Append(name);
      foreach (var a in attrs) sb.Append(s.Eol).Append(attrIndent).Append(a);
      if (selfClose) { sb.Append(" />"); return; }
      sb.Append('>');
    }

    // element / mixed children
    WriteNodes(sb, e.Nodes(), depth + 1, s, topLevel: false);
    sb.Append(s.Eol).Append(indent).Append("</").Append(name).Append('>');
  }

  static string Repeat(string unit, int n) => n <= 0 ? "" : string.Concat(Enumerable.Repeat(unit, n));
  static int CountNewlines(string s) => s.Count(c => c == '\n');
  static string EscapeText(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
  static string EscapeAttr(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
