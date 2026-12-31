using System.Diagnostics;
using System.Text.RegularExpressions;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Services;

public sealed record HlslSymbolInfo(string Kind, string Name, int LineNumber);

public sealed record HlslValidationResult(
    string VirtualPath,
    bool Valid,
    bool UsedExternalCompiler,
    string? CompilerName,
    IReadOnlyList<HlslSymbolInfo> Symbols,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

/// <summary>
/// HLSL syntax and optional external compiler (<c>dxc</c> / <c>fxc</c>) validation service.
/// Performs fast headless lexical/structural validation (balanced delimiters, comments, strings,
/// preprocessor conditionals, includes, symbol extraction) and optionally invokes <c>dxc</c>/<c>fxc</c>.
/// </summary>
public static partial class HlslValidationService
{
    [GeneratedRegex(@"^\s*#\s*(if|ifdef|ifndef|elif|else|endif|include)\b(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex PreprocessorRegex();

    [GeneratedRegex(@"\b(cbuffer|tbuffer|struct|Texture2D|TextureCube|SamplerState)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolDeclRegex();

    [GeneratedRegex(@"^\s*(?:float[1-4](?:x[1-4])?|void|half[1-4]?|uint[1-4]?|int[1-4]?|[A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionDeclRegex();

    public static HlslValidationResult Validate(string hlslText, string virtualPath)
    {
        var diagnostics = new List<EditorDiagnostic>();
        var symbols = new List<HlslSymbolInfo>();
        string normalized = (hlslText ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        if (string.IsNullOrWhiteSpace(normalized))
        {
            diagnostics.Add(new EditorDiagnostic("HLSL001", "error", virtualPath, "root", "HLSL shader source is empty."));
            return new HlslValidationResult(virtualPath, false, false, null, symbols, diagnostics);
        }

        var delimiterStack = new Stack<(char Open, int Line)>();
        int ifDepth = 0;
        bool inBlockComment = false;
        int blockCommentStartLine = 0;

        string[] lines = normalized.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int lineNum = i + 1;
            string line = lines[i];

            if (!inBlockComment)
            {
                Match pp = PreprocessorRegex().Match(line);
                if (pp.Success)
                {
                    string directive = pp.Groups[1].Value;
                    string rest = pp.Groups[2].Value.Trim();
                    switch (directive)
                    {
                        case "if":
                        case "ifdef":
                        case "ifndef":
                            ifDepth++;
                            break;
                        case "endif":
                            if (ifDepth == 0)
                            {
                                diagnostics.Add(new EditorDiagnostic("HLSL005", "error", virtualPath, $"line:{lineNum}", "Unmatched #endif directive."));
                            }
                            else
                            {
                                ifDepth--;
                            }
                            break;
                        case "include":
                            if (string.IsNullOrWhiteSpace(rest) || (!(rest.StartsWith('"') && rest.EndsWith('"')) && !(rest.StartsWith('<') && rest.EndsWith('>'))))
                            {
                                diagnostics.Add(new EditorDiagnostic("HLSL006", "error", virtualPath, $"line:{lineNum}", $"Malformed #include directive: '{line.Trim()}'."));
                            }
                            break;
                    }
                }
            }

            bool inString = false;
            for (int c = 0; c < line.Length; c++)
            {
                char ch = line[c];
                char next = c + 1 < line.Length ? line[c + 1] : '\0';

                if (inBlockComment)
                {
                    if (ch == '*' && next == '/')
                    {
                        inBlockComment = false;
                        c++;
                    }

                    continue;
                }

                if (inString)
                {
                    if (ch == '\\' && c + 1 < line.Length)
                    {
                        c++;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (ch == '/' && next == '/')
                {
                    break;
                }

                if (ch == '/' && next == '*')
                {
                    inBlockComment = true;
                    blockCommentStartLine = lineNum;
                    c++;
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                    continue;
                }

                if (ch is '{' or '(' or '[')
                {
                    delimiterStack.Push((ch, lineNum));
                }
                else if (ch is '}' or ')' or ']')
                {
                    char expected = ch switch { '}' => '{', ')' => '(', _ => '[' };
                    if (delimiterStack.Count == 0 || delimiterStack.Peek().Open != expected)
                    {
                        diagnostics.Add(new EditorDiagnostic("HLSL002", "error", virtualPath, $"line:{lineNum}", $"Unmatched closing '{ch}'."));
                    }
                    else
                    {
                        delimiterStack.Pop();
                    }
                }
            }

            if (inString)
            {
                diagnostics.Add(new EditorDiagnostic("HLSL003", "error", virtualPath, $"line:{lineNum}", "Unterminated string literal."));
            }

            if (!inBlockComment)
            {
                foreach (Match sym in SymbolDeclRegex().Matches(line))
                {
                    symbols.Add(new HlslSymbolInfo(sym.Groups[1].Value, sym.Groups[2].Value, lineNum));
                }

                Match fn = FunctionDeclRegex().Match(line);
                if (fn.Success && !fn.Groups[1].Value.Equals("if", StringComparison.Ordinal)
                    && !fn.Groups[1].Value.Equals("for", StringComparison.Ordinal)
                    && !fn.Groups[1].Value.Equals("while", StringComparison.Ordinal)
                    && !fn.Groups[1].Value.Equals("switch", StringComparison.Ordinal))
                {
                    symbols.Add(new HlslSymbolInfo("function", fn.Groups[1].Value, lineNum));
                }
            }
        }

        if (inBlockComment)
        {
            diagnostics.Add(new EditorDiagnostic("HLSL004", "error", virtualPath, $"line:{blockCommentStartLine}", "Unterminated block comment '/*'."));
        }

        while (delimiterStack.Count > 0)
        {
            (char open, int openLine) = delimiterStack.Pop();
            diagnostics.Add(new EditorDiagnostic("HLSL002", "error", virtualPath, $"line:{openLine}", $"Unclosed '{open}' opened at line {openLine}."));
        }

        if (ifDepth > 0)
        {
            diagnostics.Add(new EditorDiagnostic("HLSL005", "error", virtualPath, "eof", $"Unclosed preprocessor #if/#ifdef block ({ifDepth} remaining)."));
        }

        bool valid = !diagnostics.Any(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
        return new HlslValidationResult(virtualPath, valid, false, null, symbols, diagnostics);
    }

    /// <summary>
    /// Runs structural validation and, if an external compiler (<c>dxc</c> or <c>fxc</c>) is supplied or found on PATH,
    /// compiles the shader entry point headlessly to capture compiler diagnostics.
    /// </summary>
    public static HlslValidationResult ValidateWithOptionalCompiler(
        string hlslText,
        string virtualPath,
        string entryPoint = "main",
        string profile = "ps_5_0",
        string? compilerPath = null)
    {
        HlslValidationResult structural = Validate(hlslText, virtualPath);
        if (!structural.Valid || string.IsNullOrWhiteSpace(compilerPath) || !File.Exists(compilerPath))
        {
            return structural;
        }

        string tempFile = Path.Combine(Path.GetTempPath(), $"le-hlsl-{Guid.NewGuid():N}.hlsl");
        try
        {
            File.WriteAllText(tempFile, hlslText);
            var psi = new ProcessStartInfo
            {
                FileName = compilerPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("/T");
            psi.ArgumentList.Add(profile);
            psi.ArgumentList.Add("/E");
            psi.ArgumentList.Add(entryPoint);
            psi.ArgumentList.Add(tempFile);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return structural;
            }

            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return structural;
            }

            var diags = structural.Diagnostics.ToList();
            if (proc.ExitCode != 0)
            {
                foreach (string errLine in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    diags.Add(new EditorDiagnostic("HLSL_COMP", "error", virtualPath, "compiler", errLine));
                }
            }

            bool valid = !diags.Any(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
            return new HlslValidationResult(virtualPath, valid, true, Path.GetFileName(compilerPath), structural.Symbols, diags);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { /* ignore */ }
        }
    }
}
