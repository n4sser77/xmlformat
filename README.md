# xmlformat

A single-file, native-AOT .NET 10 tool that formats XML / MSBuild project files
(`.csproj`, `.props`, `.targets`, `.xml`) **according to the nearest `.editorconfig`** —
without collapsing long elements or mangling templated files.

It exists because the usual options misbehave on MSBuild project XML:

- `xmllint --format`, most XML LSPs (incl. easy-dotnet's ProjX), and generic
  pretty-printers ignore `.editorconfig` and cram every element's attributes onto a
  single line — wrecking intentionally multi-line elements like `<WriteLinesToFile …>`.
- They also corrupt cookiecutter/jinja-templated projects (`{% if %}` / `{{ var }}`).

`xmlformat` follows the committed team style instead: `.editorconfig`-driven indentation,
attribute wrapping only when a line would exceed `max_line_length`, and a `--jinja-safe`
mode that leaves templated files untouched.

## What it honours from `.editorconfig`

Resolved from the target file upward, stopping at `root = true`, nearer files winning:

| property | effect |
| --- | --- |
| `indent_style`, `indent_size`, `tab_width` | indentation (spaces or tabs) |
| `end_of_line` | `lf` / `crlf` / `cr` |
| `trim_trailing_whitespace` | strip trailing whitespace per line |
| `insert_final_newline` | ensure exactly one trailing newline |
| `max_line_length` | threshold above which a start tag wraps to one-attribute-per-line (default 120) |

## Formatting behaviour

- **Attributes stay inline** until the start tag would exceed `max_line_length`, then
  each attribute goes on its own line indented one level, with `/>` (or `>`) appended to
  the last attribute — matching the hand-maintained team layout.
- **Blank lines authored between elements are preserved** (collapsed to a single blank).
  The tool never *invents* blank lines that weren't in the source.
- **Idempotent** — formatting already-formatted output is a no-op.
- Comments, processing instructions, CDATA and text content are preserved; attribute and
  text values are XML-escaped correctly (`&`, `<`, `>`, `"`).

## Safety: `--jinja-safe`

Cookiecutter templates interleave jinja with XML. Block tags (`{% … %}`) can't be safely
reflowed, and jinja comparison operators would be entity-escaped. With `--jinja-safe`, any
file containing `{%`, `{{`, or `{#` is left **byte-for-byte unchanged**. On any XML parse
error in stdin mode the tool also returns the input unchanged, so an editor buffer can
never be corrupted.

## Usage

```bash
xml_format <file>                 # print formatted result to stdout
xml_format <file> --write         # format the file in place
xml_format <file> --check         # exit 1 if the file is not already formatted (CI)
xml_format <file> --jinja-safe    # skip files containing jinja markers

# editor / conform integration (reads stdin, resolves .editorconfig from the real path):
xml_format --stdin --stdin-filepath <path> --jinja-safe
```

## Build

Requires the .NET 10 SDK (file-based apps) and a C toolchain (`clang`) for the AOT publish.

```bash
# run directly (JIT, ~1s startup — fine for one-offs)
dotnet run xml_format.cs -- <file>

# native AOT single binary (~8 MB, ~3 ms startup — use this for editor/CI)
dotnet publish xml_format.cs -o ./publish
cp ./publish/xml_format ~/.local/bin/xml_format
```

The AOT binary is standalone (no .NET runtime needed) but architecture-specific — rebuild
per platform.

## Neovim (conform + `<leader>cf`)

`~/.config/nvim/lua/plugins/xmlformat.lua` registers it as a conform formatter for the
`xml` filetype (which covers `.csproj`/`.props`/`.targets`), invoked over stdin with
`--jinja-safe`. Pair it with disabling easy-dotnet's ProjX LSP formatting so `<leader>cf`
routes through this tool instead of the attribute-collapsing default.
