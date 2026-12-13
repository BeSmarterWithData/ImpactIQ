// Fabric App Extract Script
// Parses the saved, extracted frontend scripts of Fabric App backups and writes the query catalog that the
// PowerShell extract turns into worksheet rows. Tabular Editor 2 runs it against Blank Model.bim; the request
// file path arrives in the IMPACTIQ_FABRIC_APP_EXTRACT_REQUEST environment variable.
// Tabular Editor 2 compiles C# 5 and accepts type declarations only before the executable statements, so the
// code below is plain C# 5 classes followed by a single Run() call.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// PowerShell's -eq, -in and -match are case-insensitive unless written -ceq, -cin or -cmatch. The parser logic was
// ported from PowerShell, so these helpers keep each comparison's case rule explicit.
static class FaPs
{
    public static bool Eq(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public static bool In(string value, params string[] set)
    {
        for (int i = 0; i < set.Length; i++) { if (string.Equals(value, set[i], StringComparison.OrdinalIgnoreCase)) return true; }
        return false;
    }

    public static bool CIn(string value, params string[] set)
    {
        for (int i = 0; i < set.Length; i++) { if (string.Equals(value, set[i], StringComparison.Ordinal)) return true; }
        return false;
    }

    public static string[] Append(string[] items, string item)
    {
        string[] result = new string[items.Length + 1];
        Array.Copy(items, result, items.Length);
        result[items.Length] = item;
        return result;
    }

    public static List<string> SortedIgnoreCase(IEnumerable<string> values)
    {
        List<string> list = new List<string>(values);
        list.Sort(StringComparer.CurrentCultureIgnoreCase);
        return list;
    }

    public static string CollapseWhitespace(string text)
    {
        return Regex.Replace(text, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
    }
}

class FaTok
{
    public string Kind;
    public string Value;
    public int Start;
    public int End;

    public FaTok(string kind, string value, int start, int end)
    {
        Kind = kind; Value = value; Start = start; End = end;
    }
}

class FaQuery
{
    public string Symbol;
    public string Evidence;
    public string Text;
    public List<string> Expressions = new List<string>();
    // Interpolations that only carry data (numbers, escaped text, value lists); they cannot declare or name DAX objects.
    public List<string> ValueExpressions = new List<string>();
    public List<string> ComposedRows = new List<string>();
    public int Start;
    public int End;
    public int Line;
    public int Column;
    public List<string> ConnectionAliases = new List<string>();
    public string UnexpandedSource = "";
    public JObject Placement;
    public string Construction = "";
    public string RouteCondition = "";
    public List<string[]> ResultLabels;
}

// Behaviour switches. Improved resolves minified names by scope and recognises value-only helpers and JavaScript
// artifacts; strictParity (a request flag) restores the original PowerShell parser's behaviour for regression tests.
static class FaOptions
{
    public static bool Improved = true;
}

class FaBinding
{
    public string Kind;
    public string[] Parameters;
    public string Text;
    public Dictionary<string, string> Locals;
    public int Position;
    public int ScopeStart;
    public int ScopeEnd;
    public Dictionary<string, FaBinding> Home;
    // Other bindings of the same name in different scopes (minified bundles reuse short names).
    public FaBinding Next;
    // Source spans (start, end pairs) inside this binding's scope where another declaration of the name hides it.
    public List<int> Excluded;
    public int NameIndex;

    public FaBinding Copy()
    {
        return (FaBinding)MemberwiseClone();
    }
}

class FaDecl
{
    public string Name;
    public int Start;
    public int End;
    public int TokenIndex;
}

// A declaration of a name and the source span in which it is visible.
class FaNameDecl
{
    public int Index;
    public string Keyword;
    public int ScopeStart;
    public int ScopeEnd;
}

// A function whose first parameter is returned after literal placeholder substitutions.
class FaFillWrapper
{
    public string Name;
    public int NameIndex;
    public int ExpressionPosition;
    public List<string[]> Fills;
}

class FaFunctionScope
{
    public int Start;
    public int End;
    public List<string> Names = new List<string>();
}

class FaImport
{
    public string Local;
    public string Name;
    public string From;
}

class FaCatalog
{
    public List<FaQuery> Queries = new List<FaQuery>();
    public List<FaModelMapping> ModelMappings = new List<FaModelMapping>();
    public List<string> ScriptReferences = new List<string>();
    public Dictionary<string, string> Constants = new Dictionary<string, string>(StringComparer.Ordinal);
    public List<string> FieldCatalog = new List<string>();
    public List<string[]> ColumnAliases = new List<string[]>();
    public List<FaImport> Imports = new List<FaImport>();
    public Dictionary<string, string> Exports = new Dictionary<string, string>(StringComparer.Ordinal);
    public Dictionary<string, FaBinding> Bindings = new Dictionary<string, FaBinding>(StringComparer.Ordinal);
    public List<string> ShadowedNames = new List<string>();
    public bool BindingsDeferred;
    public string DeferredSource;
}

class FaModelMapping
{
    public string Alias;
    public string WorkspaceId;
    public string ModelId;
}

class FaScopeEntry
{
    public bool Expand;
    public string Text;
}

class FaTemplateResult
{
    public string Text;
    public List<string> Expressions;
    public bool Failed;
}

// Expands `${...}` interpolations of a captured template whose names are bound to string/template constants or to
// functions that return templates. Interpolations that cannot be determined statically are left exactly as written.
class FaTemplateExpander
{
    static readonly Regex RegexLiteralPattern = new Regex(@"\G/(?:\\[^\r\n]|\[(?:\\[^\r\n]|[^\]\\\r\n])*\]|[^/\\\[\r\n])+/[a-z]*", RegexOptions.CultureInvariant);
    static readonly Regex IdentifierOnly = new Regex(@"^[A-Za-z_$][\w$]*$", RegexOptions.CultureInvariant);
    static readonly Regex IdentifierHead = new Regex(@"^[A-Za-z_$][\w$]*", RegexOptions.CultureInvariant);
    static readonly Regex CallPattern = new Regex(@"^(?<name>[A-Za-z_$][\w$]*)\s*\((?<arguments>[\s\S]*)\)$", RegexOptions.CultureInvariant);
    static readonly Regex LiteralArgument = new Regex(@"^(?<quote>[""'])(?<body>(?:\\[\s\S]|(?!\k<quote>)[^\\])*)\k<quote>$", RegexOptions.CultureInvariant);
    static readonly Regex IdentifierStart = new Regex(@"[A-Za-z_$]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex IdentifierPart = new Regex(@"[\w$.]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Set when a `${...}` span cannot be delimited reliably; the caller then keeps the text and expressions it already had.
    bool failed;

    public static FaTemplateResult Expand(string text, int position, Dictionary<string, FaBinding> bindings)
    {
        FaTemplateExpander expander = new FaTemplateExpander();
        string expanded = expander.ExpandText(text, position, 0, new string[0], NewScope(), bindings);
        List<string> expressions = expander.GetExpressions(expanded);
        if (expander.failed) return new FaTemplateResult { Text = text, Expressions = null, Failed = true };
        return new FaTemplateResult { Text = expanded, Expressions = expressions, Failed = false };
    }

    static Dictionary<string, FaScopeEntry> NewScope()
    {
        return new Dictionary<string, FaScopeEntry>(StringComparer.OrdinalIgnoreCase);
    }

    // End index of the string, template or regular-expression literal that starts at index: -1 when it is
    // unterminated, -2 when no literal starts there. A lone quote inside a regex (`/"/g`) must not start a string.
    int SkipLiteral(string text, int index)
    {
        char c = text[index];
        if (c == '`') return SkipTemplate(text, index);
        if (c == '"' || c == '\'')
        {
            int end = index + 1;
            while (end < text.Length && text[end] != c) { if (text[end] == '\\') end++; end++; }
            if (end >= text.Length) return -1;
            return end;
        }
        if (c == '/' && index + 1 < text.Length && text[index + 1] != '/' && text[index + 1] != '*')
        {
            int before = index - 1;
            while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
            if (before < 0 || "(,=:[!&|?{};+-*%<>~^".IndexOf(text[before]) >= 0)
            {
                Match match = RegexLiteralPattern.Match(text, index);
                if (match.Success) return index + match.Length - 1;
            }
        }
        return -2;
    }

    int SkipTemplate(string text, int start)
    {
        int cursor = start + 1;
        while (cursor < text.Length)
        {
            char c = text[cursor];
            if (c == '\\') { cursor += 2; continue; }
            if (c == '`') return cursor;
            if (c == '$' && cursor + 1 < text.Length && text[cursor + 1] == '{')
            {
                int close = FindExpressionEnd(text, cursor + 2);
                if (close < 0) return -1;
                cursor = close + 1;
                continue;
            }
            cursor++;
        }
        return -1;
    }

    // Index of the `}` that closes an interpolation whose body starts at start, or -1.
    int FindExpressionEnd(string text, int start)
    {
        int depth = 1;
        int cursor = start;
        while (cursor < text.Length)
        {
            char c = text[cursor];
            int end = SkipLiteral(text, cursor);
            if (end == -1) return -1;
            if (end >= 0) { cursor = end + 1; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return cursor;
            }
            cursor++;
        }
        return -1;
    }

    // Index of the `)` matching the `(` at open, or -1.
    int FindCallEnd(string text, int open)
    {
        int depth = 0;
        int cursor = open;
        while (cursor < text.Length)
        {
            char c = text[cursor];
            int end = SkipLiteral(text, cursor);
            if (end == -1) return -1;
            if (end >= 0) { cursor = end + 1; continue; }
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return cursor;
            }
            cursor++;
        }
        return -1;
    }

    // Every `${...}` interpolation inside an expression's text, including nested ones.
    public static List<string> NestedInterpolations(string text)
    {
        FaTemplateExpander expander = new FaTemplateExpander();
        List<string> found = new List<string>();
        int cursor = 0;
        int open;
        while ((open = text.IndexOf("${", cursor, StringComparison.Ordinal)) >= 0)
        {
            int close = expander.FindExpressionEnd(text, open + 2);
            if (close < 0) break;
            found.Add(text.Substring(open + 2, close - open - 2));
            cursor = open + 2;
        }
        return found;
    }

    // Replaces each top-level interpolation with a marker no DAX reference can span, or null when one cannot be delimited.
    public static string StripInterpolations(string text)
    {
        FaTemplateExpander expander = new FaTemplateExpander();
        StringBuilder builder = new StringBuilder();
        int cursor = 0;
        int open;
        while ((open = text.IndexOf("${", cursor, StringComparison.Ordinal)) >= 0)
        {
            int close = expander.FindExpressionEnd(text, open + 2);
            if (close < 0) return null;
            builder.Append(text, cursor, open - cursor).Append('\u0001');
            cursor = close + 1;
        }
        builder.Append(text, cursor, text.Length - cursor);
        return builder.ToString();
    }

    // `receiver.replace("A", x).replaceAll("B", y)` as (placeholder, replacement expression) pairs, or null for anything else.
    public static List<string[]> ReplaceChain(string expression, string receiver)
    {
        FaTemplateExpander expander = new FaTemplateExpander();
        string text = expression.Trim();
        if (text.Length <= receiver.Length || !text.StartsWith(receiver, StringComparison.Ordinal) ||
            !(char.IsWhiteSpace(text[receiver.Length]) || text[receiver.Length] == '.')) return null;
        List<string[]> pairs = new List<string[]>();
        int cursor = receiver.Length;
        while (true)
        {
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
            if (cursor >= text.Length) break;
            if (text[cursor] != '.') return null;
            cursor++;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
            if (string.CompareOrdinal(text, cursor, "replaceAll", 0, 10) == 0) cursor += 10;
            else if (string.CompareOrdinal(text, cursor, "replace", 0, 7) == 0) cursor += 7;
            else return null;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
            if (cursor >= text.Length || text[cursor] != '(') return null;
            int close = expander.FindCallEnd(text, cursor);
            if (close < 0) return null;
            List<string> arguments = expander.SplitArguments(text.Substring(cursor + 1, close - cursor - 1));
            if (arguments == null || arguments.Count != 2) return null;
            string placeholder = arguments[0].Trim();
            if (placeholder.Length < 3 || (placeholder[0] != '`' && placeholder[0] != '"' && placeholder[0] != '\'') ||
                placeholder[placeholder.Length - 1] != placeholder[0] || placeholder.IndexOf("${", StringComparison.Ordinal) >= 0 ||
                placeholder.IndexOf('\\') >= 0) return null;
            pairs.Add(new string[] { placeholder.Substring(1, placeholder.Length - 2), arguments[1].Trim() });
            cursor = close + 1;
        }
        return pairs.Count > 0 ? pairs : null;
    }

    List<string> GetExpressions(string text)
    {
        List<string> expressions = new List<string>();
        int cursor = 0;
        int open;
        while ((open = text.IndexOf("${", cursor, StringComparison.Ordinal)) >= 0)
        {
            int close = FindExpressionEnd(text, open + 2);
            if (close < 0) { failed = true; break; }
            expressions.Add(text.Substring(open + 2, close - open - 2));
            cursor = close + 1;
        }
        return expressions;
    }

    // Top-level comma-separated arguments of a call body, or null when it is not one balanced argument list.
    List<string> SplitArguments(string text)
    {
        List<string> parts = new List<string>();
        int depth = 0;
        int start = 0;
        int cursor = 0;
        while (cursor < text.Length)
        {
            char c = text[cursor];
            int end = SkipLiteral(text, cursor);
            if (end == -1) return null;
            if (end >= 0) { cursor = end + 1; continue; }
            if (c == '(' || c == '[' || c == '{') depth++;
            else if (c == ')' || c == ']' || c == '}')
            {
                depth--;
                if (depth < 0) return null;
            }
            else if (c == ',' && depth == 0)
            {
                parts.Add(text.Substring(start, cursor - start));
                start = cursor + 1;
            }
            cursor++;
        }
        if (depth != 0) return null;
        if (text.Trim().Length > 0) parts.Add(text.Substring(start));
        return parts;
    }

    static bool IsVisible(FaBinding binding, int position)
    {
        if (binding.ScopeEnd >= 0 && (position < binding.ScopeStart || position > binding.ScopeEnd)) return false;
        if (binding.Excluded != null)
        {
            for (int i = 0; i + 1 < binding.Excluded.Count; i += 2)
            {
                if (position >= binding.Excluded[i] && position <= binding.Excluded[i + 1]) return false;
            }
        }
        return true;
    }

    // The innermost binding of the name that is visible at position, when it has the requested kind.
    public static FaBinding FindBinding(Dictionary<string, FaBinding> table, string name, string kind, int position)
    {
        return GetBinding(table, name, kind, position);
    }

    static FaBinding GetBinding(Dictionary<string, FaBinding> table, string name, string kind, int position)
    {
        FaBinding head;
        if (!table.TryGetValue(name, out head)) return null;
        FaBinding best = null;
        for (FaBinding candidate = head; candidate != null; candidate = candidate.Next)
        {
            if (!IsVisible(candidate, position)) continue;
            if (best == null || (candidate.ScopeEnd < 0 ? -1 : candidate.ScopeStart) > (best.ScopeEnd < 0 ? -1 : best.ScopeStart)) best = candidate;
        }
        if (best != null && string.Equals(best.Kind, kind, StringComparison.Ordinal)) return best;
        return null;
    }

    // scope maps names visible inside the function being expanded to their text: arguments (used as given) and
    // local constants (expanded in the same scope). table is the binding table the text belongs to.
    string ExpandText(string text, int position, int depth, string[] active, Dictionary<string, FaScopeEntry> scope, Dictionary<string, FaBinding> table)
    {
        StringBuilder builder = new StringBuilder();
        int cursor = 0;
        while (cursor < text.Length)
        {
            int open = text.IndexOf("${", cursor, StringComparison.Ordinal);
            if (open < 0) { builder.Append(text.Substring(cursor)); break; }
            builder.Append(text.Substring(cursor, open - cursor));
            int close = FindExpressionEnd(text, open + 2);
            if (close < 0) { failed = true; builder.Append(text.Substring(open)); break; }
            string replacement = ResolveExpression(text.Substring(open + 2, close - open - 2), position, depth, active, scope, table, false);
            builder.Append(replacement != null ? replacement : text.Substring(open, close - open + 1));
            cursor = close + 1;
        }
        return builder.ToString();
    }

    // Replaces calls to inlinable helpers inside a larger expression (a conditional branch, for example) with the
    // helper's text as a template literal, so the dependency stage sees it like any other template branch.
    string ExpandCalls(string expression, int position, int depth, string[] active, Dictionary<string, FaScopeEntry> scope, Dictionary<string, FaBinding> table)
    {
        StringBuilder builder = new StringBuilder();
        bool changed = false;
        int cursor = 0;
        while (cursor < expression.Length)
        {
            char c = expression[cursor];
            int literalEnd = SkipLiteral(expression, cursor);
            if (literalEnd == -1) { builder.Append(expression.Substring(cursor)); break; }
            if (literalEnd >= 0)
            {
                builder.Append(expression.Substring(cursor, literalEnd - cursor + 1));
                cursor = literalEnd + 1;
                continue;
            }
            if (IdentifierStart.IsMatch(c.ToString()) && (cursor == 0 || !IdentifierPart.IsMatch(expression[cursor - 1].ToString())))
            {
                string identifier = IdentifierHead.Match(expression.Substring(cursor)).Value;
                int afterIdentifier = cursor + identifier.Length;
                int parenthesis = afterIdentifier;
                while (parenthesis < expression.Length && char.IsWhiteSpace(expression[parenthesis])) parenthesis++;
                if (parenthesis < expression.Length && expression[parenthesis] == '(' && GetBinding(table, identifier, "Function", position) != null)
                {
                    int close = FindCallEnd(expression, parenthesis);
                    if (close >= 0)
                    {
                        string resolved = ResolveExpression(expression.Substring(cursor, close - cursor + 1), position, depth, active, scope, table, true);
                        if (resolved != null)
                        {
                            builder.Append("`" + resolved.Replace("\\", "\\\\").Replace("`", "\\`") + "`");
                            changed = true;
                            cursor = close + 1;
                            continue;
                        }
                    }
                }
                builder.Append(identifier);
                cursor = afterIdentifier;
                continue;
            }
            builder.Append(c);
            cursor++;
        }
        return changed ? builder.ToString() : null;
    }

    // The text an interpolation contributes, or null when it cannot be determined statically.
    string ResolveExpression(string expression, int position, int depth, string[] active, Dictionary<string, FaScopeEntry> scope, Dictionary<string, FaBinding> table, bool noEmbedded)
    {
        if (depth >= 4) return null;
        string trimmed = expression.Trim();
        if (IdentifierOnly.IsMatch(trimmed))
        {
            FaScopeEntry entry;
            if (scope != null && scope.TryGetValue(trimmed, out entry))
            {
                if (!entry.Expand) return entry.Text;
                if (Array.IndexOf(active, "local:" + trimmed) >= 0) return null;
                return ExpandText(entry.Text, position, depth + 1, FaPs.Append(active, "local:" + trimmed), scope, table);
            }
            FaBinding constant = GetBinding(table, trimmed, "Constant", position);
            if (constant == null || Array.IndexOf(active, trimmed) >= 0 || !IsVisible(constant, position)) return null;
            Dictionary<string, FaBinding> constantHome = constant.Home != null ? constant.Home : table;
            return ExpandText(constant.Text, constant.Position, depth + 1, FaPs.Append(active, trimmed), NewScope(), constantHome);
        }
        Match call = CallPattern.Match(trimmed);
        if (call.Success)
        {
            string name = call.Groups["name"].Value;
            FaBinding function = GetBinding(table, name, "Function", position);
            List<string> arguments = function != null ? SplitArguments(call.Groups["arguments"].Value) : null;
            if (function != null && arguments != null)
            {
                if (Array.IndexOf(active, name) >= 0 || !IsVisible(function, position) || arguments.Count > function.Parameters.Length) return null;
                Dictionary<string, FaScopeEntry> functionScope = NewScope();
                for (int i = 0; i < arguments.Count; i++)
                {
                    string slot = i < function.Parameters.Length ? function.Parameters[i] : null;
                    if (string.IsNullOrEmpty(slot)) continue;
                    string argumentText = arguments[i].Trim();
                    // A plain quoted literal is substituted as its text; anything else stays a runtime expression of the caller.
                    Match literal = LiteralArgument.Match(argumentText);
                    string literalText = null;
                    if (literal.Success)
                    {
                        try { literalText = Regex.Unescape(literal.Groups["body"].Value); }
                        catch (Exception) { literalText = literal.Groups["body"].Value; }
                    }
                    FaScopeEntry slotEntry = new FaScopeEntry();
                    slotEntry.Expand = false;
                    slotEntry.Text = literal.Success ? literalText : "${" + argumentText + "}";
                    functionScope[slot] = slotEntry;
                }
                if (function.Locals != null)
                {
                    foreach (string localName in function.Locals.Keys)
                    {
                        if (!functionScope.ContainsKey(localName))
                        {
                            FaScopeEntry localEntry = new FaScopeEntry();
                            localEntry.Expand = true;
                            localEntry.Text = function.Locals[localName];
                            functionScope[localName] = localEntry;
                        }
                    }
                }
                Dictionary<string, FaBinding> functionHome = function.Home != null ? function.Home : table;
                return ExpandText(function.Text, function.Position, depth + 1, FaPs.Append(active, name), functionScope, functionHome);
            }
        }
        if (noEmbedded) return null;
        string modified = ExpandCalls(trimmed, position, depth + 1, active, scope, table);
        if (modified != null) return "${" + modified + "}";
        return null;
    }
}

class FaRange
{
    public string Name;
    public int Start;
    public int End;
    public int OpenIndex;
    public int CloseIndex;
    public int ParameterOpen;
    public string[] Parameters;
}

class FaArg
{
    public int Start;
    public int End;
}

class FaInlineParameters
{
    public string[] Parameters;
    public int Close;
}

class FaDeclFrame
{
    public int Paren;
    public int Bracket;
    public int Brace;
    public string Keyword;
}

class FaSpecifier
{
    public string Name;
    public string Alias;
}

class FaSpecifiers
{
    public List<FaSpecifier> Items;
    public int Close;
}

class FaRouteParameter
{
    public string Name;
    public FaArg Default;
}

class FaRouteNode
{
    public string Key;
    public int Start;
    public int End;
    public string Scope;
    public string Kind;
    public List<string> Values = new List<string>();
    public HashSet<string> ValueSet = new HashSet<string>(StringComparer.Ordinal);
    public Dictionary<string, bool> Dependents = new Dictionary<string, bool>(StringComparer.Ordinal);
}

class FaRouteValue
{
    public FaRouteNode Node;
    public string Value;
}

class FaRouteCall
{
    public string Caller;
    public string Callee;
    public FaArg[] Arguments;
}

class FaRouteSymbol<T>
{
    public string Scope;
    public T Value;
}

class FaModelRoute
{
    public int ParameterIndex;
    public int QueryStart;
    public int QueryEnd;
    public int QueryParameterIndex;
    public FaRange Range;
}

class FaSourceCall
{
    public int Index;
    public string Alias;
}

// Ordered set of strings: the PowerShell code relied on HashSet enumeration following insertion order.
class FaOrderedSet
{
    List<string> items = new List<string>();
    HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

    public bool Add(string value)
    {
        if (!seen.Add(value)) return false;
        items.Add(value);
        return true;
    }

    public int Count { get { return items.Count; } }
    public List<string> Items { get { return items; } }
}

// Port of Get-FabricAppDaxSource. Token kinds, offsets and every heuristic follow the PowerShell parser so the
// resulting query catalog is the same; comments mark the places where PowerShell semantics needed care.
class FaParser
{
    static readonly Regex Lex = new Regex(@"\G(?:(?<space>\s+)|(?<comment>//[^\r\n]*|/\*[\s\S]*?\*/)|(?<string>""(?:\\[\s\S]|[^""\\\r\n])*""|'(?:\\[\s\S]|[^'\\\r\n])*')|(?<word>[a-zA-Z_$][\w$]*)|(?<number>\d+(?:\.\d+)?)|(?<punct>=>|\+\+|--|&&|\|\||\?\?|[^\s]))", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly int GroupSpace = Lex.GroupNumberFromName("space");
    static readonly int GroupComment = Lex.GroupNumberFromName("comment");
    static readonly int GroupString = Lex.GroupNumberFromName("string");
    static readonly int GroupWord = Lex.GroupNumberFromName("word");
    static readonly Regex RegexLiteral = new Regex(@"\G/(?:\\[^\r\n]|\[(?:\\[^\r\n]|[^\]\\\r\n])*\]|[^/\\\[\r\n])+/[a-z]*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex TemplateChunk = new Regex(@"\G(?:[^`\\$]+|\\(?:\r\n|[\s\S])|\$(?!\{))+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex EscapePattern = new Regex(@"\\(?:\r\n|[\s\S])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    const string QueryStartPattern = @"^(?:\s+|(?://|--)[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*";
    static readonly Regex QueryHead = new Regex(QueryStartPattern + @"(?:EVALUATE|DEFINE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex QueryHeadWithVar = new Regex(QueryStartPattern + @"(?:EVALUATE|DEFINE|VAR)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ConfigFragment = new Regex(@"^\[[A-Za-z_][^\]\r\n]*\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ConfigArtifact = new Regex(@"^\[(?:object [A-Z]\w*|[^\]]*[""'=\\<>][^\]]*|(?:[A-Za-z0-9]-[A-Za-z0-9])+)\]$", RegexOptions.CultureInvariant);
    // Further JavaScript runtime artifacts: inspected-object markers and lowercase kebab/dotted identifiers.
    static readonly Regex ConfigArtifactExtra = new Regex(@"^\[(?:object [A-Za-z]\w*|null|undefined|NaN|Infinity|Circular|Object|Array|Function|Symbol|Getter|Setter|Getter/Setter|[a-z0-9]+(?:[-.][a-z0-9]+)+)\]$", RegexOptions.CultureInvariant);
    static readonly Regex QuotedTableColumn = new Regex(@"'[^'\r\n]+'\[[^\]\r\n]+\]", RegexOptions.CultureInvariant);
    static readonly Regex ExactQualifiedField = new Regex(@"\A\s*'(?:[^'\r\n]|'')+'\s*\[(?:[^\]\r\n]|\]\])+\]\s*\z", RegexOptions.CultureInvariant);
    static readonly Regex TableOrMeasure = new Regex(@"'[^'\r\n]+'\s*\[[^\]\r\n]+\]|(?<![\w'\]])\[[A-Za-z_][^\]\r\n]*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex DaxFunctionOrKeyword = new Regex(@"(?<![\w.])[A-Z][A-Z0-9.]{2,}\s*\(|\b(?:EVALUATE|DEFINE|VAR)\b", RegexOptions.CultureInvariant);
    static readonly Regex OwnerPattern = new Regex(@"(?:function\s+(?<name>[\w$]+)\([^{}]*\)\s*\{\s*return\s*|(?:const|let|var)\s+(?<name>[\w$]+)\s*=\s*)$", RegexOptions.CultureInvariant);
    static readonly Regex ScriptReference = new Regex(@"^(?:\.{0,2}/|https://)[^\s]+\.m?js(?:\?[^\s]*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex HexRun = new Regex(@"^[0-9a-fA-F]+$", RegexOptions.CultureInvariant);
    static readonly Regex HexBraced = new Regex(@"^[0-9a-fA-F]{1,6}$", RegexOptions.CultureInvariant);
    static readonly Regex IdentifierValue = new Regex(@"^[a-zA-Z_$][\w$]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ConnectionWords = new Regex(@"\b(?:connection|semanticModel|semanticModels|dax|query)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex WrapperCall = new Regex(@"(?<![\w$])[a-zA-Z_$][\w$]*\s*\(\s*[""'](?<route>[a-zA-Z_$][\w$]*)[""']\s*,", RegexOptions.CultureInvariant);
    static readonly HashSet<string> RegexPrecursors = new HashSet<string>(new string[] { "(", "[", "{", ",", ":", ";", "=", "=>", "!", "?", "&&", "||", "??", "+", "-", "*", "/", "%", "&", "|", "^", "~", "<", ">", "return", "throw", "case", "typeof", "void", "delete", "yield" }, StringComparer.OrdinalIgnoreCase);

    string src;
    bool requireBindings;
    List<FaTok> tokens = new List<FaTok>();
    List<FaQuery> queries = new List<FaQuery>();
    List<string> references = new List<string>();
    HashSet<string> referenceSet = new HashSet<string>(StringComparer.Ordinal);
    int pos;
    int depth;
    int queryCount;
    int fragmentCount;
    List<FaModelMapping> modelMappings = new List<FaModelMapping>();
    List<FaQuery> ordered;
    Dictionary<int, int> literalTokenByStart = new Dictionary<int, int>();
    Dictionary<int, FaQuery[]> queriesByToken = new Dictionary<int, FaQuery[]>();
    int tokenCount;
    Dictionary<int, int> tokenCloseByOpen = new Dictionary<int, int>();
    Dictionary<int, int> punctCloseByOpen = new Dictionary<int, int>();
    Dictionary<string, List<int>> callSitesByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
    List<int> legacyRouteSites = new List<int>();
    int[] nextRoundOpen;
    int[] nextBraceOpen;
    int[] valueEndByStart;
    Dictionary<int, FaArg[]> argumentRangesByOpen = new Dictionary<int, FaArg[]>();
    Dictionary<string, string> aliasVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    List<FaRange> functionRanges = new List<FaRange>();

    public static FaCatalog Parse(string source, bool requireBindings)
    {
        FaParser parser = new FaParser();
        parser.src = source;
        parser.requireBindings = requireBindings;
        FaCatalog result = parser.Run();
        if (FaOptions.Improved) parser.ReadVisualBindings(result);
        return result;
    }

    // Read only direct properties, skipping nested expressions with the existing delimiter index.
    // A computed/spread object can override its own properties, so leave it to ordinary DAX discovery.
    Dictionary<string, int> StaticProperties(int open)
    {
        var properties = new Dictionary<string, int>(StringComparer.Ordinal);
        int end = FindClose(open);
        if (!CIs(open, "{") || K(open) != "punct" || end < 0) return properties;
        for (int i = open + 1; i < end; i++)
        {
            if (K(i) == "punct" && CIs(i, ",")) continue;
            if (!(K(i) == "word" || IsStringValue(i)) || !CIs(i + 1, ":") || properties.ContainsKey(V(i)))
                return new Dictionary<string, int>();
            string key = V(i);
            int value = i + 2;
            i = value;
            while (i < end && !(K(i) == "punct" && CIs(i, ",")))
            {
                int close = FindClose(i);
                if (close > i && close < end) i = close;
                i++;
            }
            // Only an entire literal, object, array or negated boolean is safe to read as metadata.
            if (i == value + 1 || FindClose(value) == i - 1 || (i == value + 2 && CIs(value, "!")))
                properties.Add(key, value);
        }
        return properties;
    }

    int PropertyIndex(Dictionary<string, int> props, string key)
    {
        int index;
        return props.TryGetValue(key, out index) ? index : -1;
    }

    string PropertyText(Dictionary<string, int> props, string key)
    {
        int index = PropertyIndex(props, key);
        return IsStringValue(index) ? V(index) : "";
    }

    string PropertyFlag(Dictionary<string, int> props, string key)
    {
        int index = PropertyIndex(props, key);
        if (index < 0) return "";
        if (CIs(index, "true") || (CIs(index, "!") && CIs(index + 1, "0"))) return "True";
        if (CIs(index, "false") || (CIs(index, "!") && CIs(index + 1, "1"))) return "False";
        return "";
    }

    IEnumerable<int> ArrayObjects(Dictionary<string, int> props, string key)
    {
        int open = PropertyIndex(props, key);
        if (!CIs(open, "[") || K(open) != "punct") yield break;
        int end = FindClose(open);
        for (int i = open + 1; i < end; i++)
        {
            int close = FindClose(i);
            if (close < 0) continue;
            if (close >= end) yield break;
            if (CIs(i, "{") && (i == open + 1 || CIs(i - 1, ",")) && (close + 1 == end || CIs(close + 1, ","))) yield return i;
            i = close;
        }
    }

    // A nested report layout is stronger evidence than matching independent strings in a catalog.
    // Never attribute a field to a different visual or use a display name to choose a model.
    void ReadVisualBindings(FaCatalog catalog)
    {
        if (!src.Contains("visuals") || !src.Contains("fields")) return;
        var additions = new List<FaQuery>();
        var consumed = new HashSet<int>();
        var parents = new Stack<int>();
        for (int i = 0; i < tokens.Count; i++)
        {
            while (parents.Count > 0 && FindClose(parents.Peek()) <= i) parents.Pop();
            if (K(i) == "punct" && CIs(i, "{") && FindClose(i) > i) parents.Push(i);
            if (!CIs(i, "visuals") || !CIs(i + 1, ":") || !CIs(i + 2, "[") || parents.Count == 0) continue;
            var page = StaticProperties(parents.Peek());
            if (PropertyIndex(page, "visuals") != i + 2) continue;
            var report = parents.Count > 1 ? StaticProperties(parents.ElementAt(1)) : new Dictionary<string, int>();
            int pages = PropertyIndex(report, "pages");
            if (pages < 0 || FindClose(pages) < i) report.Clear();
            var containers = new List<int>(ArrayObjects(page, "visuals"));
            containers.Add(-1); // page filters
            foreach (int visualIndex in containers)
            {
                var visual = StaticProperties(visualIndex);
                var owner = visualIndex < 0 ? page : visual;
                foreach (string bucket in new string[] { "fields", "filters" })
                {
                    if (visualIndex < 0 && bucket == "fields") continue;
                    foreach (int objectIndex in ArrayObjects(owner, bucket))
                    {
                        var data = StaticProperties(objectIndex);
                        bool filter = bucket == "filters";
                        string kind = filter ? "" : PropertyText(data, "kind");
                        string table = filter ? "" : PropertyText(data, "table");
                        string name = filter ? "" : PropertyText(data, "name");
                        string expression = PropertyText(data, filter ? "dax" : "expression");
                        if (filter && (expression.Length == 0 || !expression.Contains("["))) continue;
                        if (!filter && (!FaPs.In(kind, "column", "measure", "aggregate") || table.Length == 0 || name.Length == 0)) continue;
                        FaQuery q = new FaQuery();
                        q.Start = tokens[objectIndex].Start;
                        q.End = tokens[FindClose(objectIndex)].End;
                        q.Symbol = (filter ? "visual_filter_" : "visual_field_") + q.Start;
                        q.Evidence = filter ? "VisualFilter" : "VisualBinding";
                        q.Text = filter ? expression : "'" + table.Replace("'", "''") + "'[" + name.Replace("]", "]]") + "]";
                        if (!filter && expression != q.Text) q.UnexpandedSource = expression;
                        q.Placement = new JObject();
                        q.Placement["report"] = PropertyText(report, "name");
                        q.Placement["page"] = PropertyText(page, "name");
                        q.Placement["pageId"] = PropertyText(page, "id");
                        q.Placement["visualId"] = PropertyText(visual, "id");
                        q.Placement["visualType"] = PropertyText(visual, "type");
                        q.Placement["role"] = filter ? (visualIndex < 0 ? "Page filter" : "Visual filter") : PropertyText(data, "role");
                        q.Placement["label"] = PropertyText(data, "label");
                        q.Placement["kind"] = kind;
                        q.Placement["hidden"] = PropertyFlag(page, "hidden");
                        q.Placement["blocked"] = PropertyFlag(visual, "blocked");
                        foreach (var level in new [] { data, visual, page, report })
                        {
                            string connection = PropertyText(level, "connection");
                            if (connection.Length > 0) { q.ConnectionAliases.Add(connection); break; }
                        }
                        // Suppress only literal mirrors within this successfully decoded placement.
                        foreach (string prop in filter ? new [] { "dax" } : new [] { "expression", "sourceExpression", "columnRef", "sourceColumnRef" })
                        {
                            int index = PropertyIndex(data, prop);
                            if (IsStringValue(index)) consumed.Add(tokens[index].Start);
                        }
                        additions.Add(q);
                    }
                }
            }
        }
        if (additions.Count == 0) return;
        int cursor = 0, line = 1, start = 0;
        foreach (FaQuery q in additions.OrderBy(x => x.Start))
        {
            while (cursor < q.Start) { if (src[cursor++] == '\n') { line++; start = cursor; } }
            q.Line = line;
            q.Column = q.Start - start + 1;
        }
        catalog.Queries = catalog.Queries.Where(q => !consumed.Contains(q.Start)).Concat(additions).OrderBy(q => q.Start).ToList();
    }

    // Token accessors mirror PowerShell: an index outside the list yields $null, which equals nothing.
    string V(int i)
    {
        return i >= 0 && i < tokens.Count ? tokens[i].Value : null;
    }

    string K(int i)
    {
        return i >= 0 && i < tokens.Count ? tokens[i].Kind : null;
    }

    bool Is(int i, string expected)
    {
        string v = V(i);
        return v != null && string.Equals(v, expected, StringComparison.OrdinalIgnoreCase);
    }

    bool CIs(int i, string expected)
    {
        string v = V(i);
        return v != null && string.Equals(v, expected, StringComparison.Ordinal);
    }

    bool In(int i, params string[] set)
    {
        string v = V(i);
        return v != null && FaPs.In(v, set);
    }

    bool CIn(int i, params string[] set)
    {
        string v = V(i);
        return v != null && FaPs.CIn(v, set);
    }

    static string DecodeJs(string text)
    {
        if (text.IndexOf('\\') < 0) return text;
        StringBuilder builder = new StringBuilder();
        int offset = 0;
        foreach (Match escape in EscapePattern.Matches(text))
        {
            if (escape.Index < offset) continue;
            builder.Append(text, offset, escape.Index - offset);
            string code = escape.Value.Substring(1);
            offset = escape.Index + escape.Length;
            if (string.Equals(code, "n", StringComparison.Ordinal)) builder.Append('\n');
            else if (string.Equals(code, "r", StringComparison.Ordinal)) builder.Append('\r');
            else if (string.Equals(code, "t", StringComparison.Ordinal)) builder.Append('\t');
            else if (string.Equals(code, "b", StringComparison.Ordinal)) builder.Append((char)8);
            else if (string.Equals(code, "f", StringComparison.Ordinal)) builder.Append((char)12);
            else if (string.Equals(code, "v", StringComparison.Ordinal)) builder.Append((char)11);
            else if (string.Equals(code, "0", StringComparison.Ordinal))
            {
                if (offset < text.Length && char.IsDigit(text[offset])) throw new Exception("Legacy octal escapes are unsupported.");
                builder.Append('\0');
            }
            else if (code == "\n" || code == "\r" || code == "\r\n") { }
            else if (FaPs.In(code, "x", "u"))
            {
                int width = FaPs.Eq(code, "x") ? 2 : 4;
                if (FaPs.Eq(code, "u") && offset < text.Length && text[offset] == '{')
                {
                    int end = text.IndexOf('}', offset);
                    if (end < 0) throw new Exception("Invalid Unicode escape.");
                    string hex = text.Substring(offset + 1, end - offset - 1);
                    if (!HexBraced.IsMatch(hex)) throw new Exception("Invalid Unicode escape.");
                    int value = Convert.ToInt32(hex, 16);
                    if (value <= 65535) builder.Append((char)value);
                    else builder.Append(char.ConvertFromUtf32(value));
                    offset = end + 1;
                }
                else
                {
                    if (offset + width > text.Length) throw new Exception("Incomplete hexadecimal escape.");
                    string hex = text.Substring(offset, width);
                    if (!HexRun.IsMatch(hex)) throw new Exception("Invalid hexadecimal escape.");
                    builder.Append((char)Convert.ToInt32(hex, 16));
                    offset += width;
                }
            }
            else if (code.Length == 1 && code[0] >= '1' && code[0] <= '9') throw new Exception("Legacy numeric escapes are unsupported.");
            else builder.Append(code);
        }
        builder.Append(text, offset, text.Length - offset);
        return builder.ToString();
    }

    void AddLiteral(int start, int end, string text, List<string> expressions)
    {
        bool isQuery = QueryHead.IsMatch(text);
        if (!isQuery && expressions.Count > 0 && text.TrimStart().StartsWith("${", StringComparison.Ordinal))
        {
            // Builders often begin with a shared DEFINE header interpolation (`${header} EVALUATE ...`).
            string remaining = text.TrimStart();
            foreach (string expression in expressions)
            {
                string marker = "${" + expression + "}";
                if (!remaining.StartsWith(marker, StringComparison.Ordinal)) break;
                remaining = remaining.Substring(marker.Length).TrimStart();
                if (!remaining.StartsWith("${", StringComparison.Ordinal)) break;
            }
            isQuery = QueryHeadWithVar.IsMatch(remaining);
        }
        bool scopePrefix = FaOptions.Improved && !isQuery && text.TrimStart().StartsWith("__", StringComparison.Ordinal) &&
            Regex.IsMatch(text, @"^\s*__[A-Z][A-Z0-9_]*__\s+EVALUATE\b", RegexOptions.CultureInvariant);
        if (scopePrefix) isQuery = true;
        string fragmentEvidence = "";
        bool shortQualifiedField = false;
        if (!isQuery && text.Length > 2 && text.IndexOf('[') >= 0)
        {
            if (expressions.Count == 0 && ConfigFragment.IsMatch(text))
            {
                // JavaScript artifacts ("[object Array]"), HTML/CSS attribute selectors and regex classes are not measure names.
                if (!ConfigArtifact.IsMatch(text) && !(FaOptions.Improved && ConfigArtifactExtra.IsMatch(text))) fragmentEvidence = "ConfigExpression";
            }
            else if (text.Length > 20 && (QuotedTableColumn.IsMatch(text) || (TableOrMeasure.IsMatch(text) && DaxFunctionOrKeyword.IsMatch(text))))
            {
                fragmentEvidence = "DaxFragment";
            }
            else if (FaOptions.Improved && expressions.Count == 0 && text.Length <= 20 && ExactQualifiedField.IsMatch(text))
            {
                fragmentEvidence = "DaxFragment";
                shortQualifiedField = true;
            }
        }
        if (isQuery || fragmentEvidence.Length > 0)
        {
            int prefixStart = Math.Max(0, start - 300);
            string prefix = src.Substring(prefixStart, start - prefixStart);
            Match owner = OwnerPattern.Match(prefix);
            string symbol;
            if (shortQualifiedField) symbol = "qualified_field_" + start;
            else if (owner.Success) symbol = owner.Groups["name"].Value;
            else if (isQuery) { queryCount++; symbol = "query_" + queryCount; }
            else { fragmentCount++; symbol = "fragment_" + fragmentCount; }
            if (owner.Success && isQuery) queryCount++;
            FaQuery query = new FaQuery();
            query.Symbol = symbol;
            query.Evidence = fragmentEvidence.Length > 0 ? fragmentEvidence : (expressions.Count > 0 ? "DynamicTemplate" : "StaticCandidate");
            if (scopePrefix) query.Evidence = "ScopedTemplate";
            query.Text = text.Trim();
            query.Expressions = new List<string>(expressions);
            query.Start = start;
            query.End = end;
            queries.Add(query);
        }
        if (expressions.Count == 0 && ScriptReference.IsMatch(text) && referenceSet.Add(text)) references.Add(text);
    }

    void ReadCode(bool untilBrace)
    {
        depth++;
        if (depth > 128) throw new Exception("JavaScript nesting limit exceeded.");
        int braceDepth = 0;
        bool regexAllowed = true;
        try
        {
            while (pos < src.Length)
            {
                int start = pos;
                Match match = Lex.Match(src, start);
                if (!match.Success) throw new Exception("Could not scan JavaScript token.");
                string value = match.Value;
                pos += match.Length;
                if (match.Groups[GroupSpace].Success || match.Groups[GroupComment].Success) continue;
                if (value == "}" && untilBrace && braceDepth == 0) return;
                if (value == "{") braceDepth++;
                if (value == "}") braceDepth--;
                if (match.Groups[GroupString].Success)
                {
                    string text = DecodeJs(value.Substring(1, value.Length - 2));
                    tokens.Add(new FaTok("string", text, start, pos));
                    AddLiteral(start, pos, text, new List<string>());
                    regexAllowed = false;
                    continue;
                }
                if (value == "\"" || value == "'") throw new Exception("Unterminated JavaScript string.");
                if (value == "`")
                {
                    StringBuilder builder = new StringBuilder();
                    List<string> expressions = new List<string>();
                    bool closed = false;
                    while (pos < src.Length)
                    {
                        Match chunk = TemplateChunk.Match(src, pos);
                        if (chunk.Success)
                        {
                            string normalized = chunk.Value.Replace("\r\n", "\n").Replace("\r", "\n");
                            builder.Append(DecodeJs(normalized));
                            pos += chunk.Length;
                        }
                        else if (src[pos] == '`') { pos++; closed = true; break; }
                        else if (pos + 1 < src.Length && src[pos] == '$' && src[pos + 1] == '{')
                        {
                            pos += 2;
                            int expressionStart = pos;
                            ReadCode(true);
                            string expression = src.Substring(expressionStart, pos - expressionStart - 1);
                            expressions.Add(expression);
                            builder.Append("${" + expression + "}");
                        }
                        else throw new Exception("Unsupported JavaScript template.");
                    }
                    if (!closed) throw new Exception("Unterminated JavaScript template.");
                    string templateText = builder.ToString();
                    tokens.Add(new FaTok("template", templateText, start, pos));
                    AddLiteral(start, pos, templateText, expressions);
                    regexAllowed = false;
                    continue;
                }
                if (value == "/" && regexAllowed)
                {
                    Match literal = RegexLiteral.Match(src, start);
                    if (!literal.Success) throw new Exception("Unterminated or unsupported JavaScript regular expression.");
                    pos = start + literal.Length;
                    tokens.Add(new FaTok("regex", "", start, pos));
                    regexAllowed = false;
                    continue;
                }
                tokens.Add(new FaTok(match.Groups[GroupWord].Success ? "word" : "punct", value, start, pos));
                regexAllowed = RegexPrecursors.Contains(value);
            }
            if (untilBrace) throw new Exception("Unterminated JavaScript template expression.");
        }
        finally { depth--; }
    }

    // Scope-resolved declaration, or the file's only `name =` in a comma-chained declaration list (minified bundles emit `const a=1,b={...}`).
    int FindLiteralDeclaration(string name, int position)
    {
        FaNameDecl declaration = ResolveName(name, position);
        if (declaration != null) return declaration.Keyword == "function" || (declaration.Keyword != "const" && IsReassigned(name, declaration.Index)) ? -1 : declaration.Index;
        int found = -1;
        for (int i = 1; i < tokens.Count - 2; i++)
        {
            if (K(i) != "word" || V(i) != name || !Is(i + 1, "=") || !(CIs(i - 1, ",") || CIn(i - 1, "const", "let", "var"))) continue;
            if (found >= 0) return -1;
            found = i;
        }
        return found >= 0 && !IsReassigned(name, found) && !functionRanges.Any(r => r.Parameters != null && Array.IndexOf(r.Parameters, name) >= 0) ? found : -1;
    }

    // A const/never-reassigned name bound to a literal string, resolved by scope (minified bundles reuse names).
    string ResolveConstantString(string name, int position)
    {
        int index = FindLiteralDeclaration(name, position);
        if (index < 0 || !Is(index + 1, "=") || !IsStringValue(index + 2) ||
            !(Is(index + 3, ",") || Is(index + 3, ";") || Is(index + 3, "}") || index + 3 >= tokens.Count)) return null;
        return tokens[index + 2].Value;
    }

    // name.member where name is declared as a literal object and member holds a literal string that is never reassigned.
    string ResolveObjectMember(string name, string member, int position)
    {
        int declarationIndex = FindLiteralDeclaration(name, position);
        if (declarationIndex < 0 || !Is(declarationIndex + 1, "=") || !Is(declarationIndex + 2, "{")) return null;
        int open = declarationIndex + 2;
        int close;
        if (!punctCloseByOpen.TryGetValue(open, out close)) return null;
        string value = null;
        for (int i = open + 1; i < close; i++)
        {
            if (Is(i, "{") || Is(i, "[") || Is(i, "("))
            {
                int inner;
                if (!punctCloseByOpen.TryGetValue(i, out inner)) return null;
                i = inner;
                continue;
            }
            if ((K(i) == "word" || K(i) == "string") && V(i) == member && Is(i + 1, ":") && IsStringValue(i + 2) && (Is(i + 3, ",") || i + 3 == close))
            {
                if (value != null) return null;
                value = tokens[i + 2].Value;
            }
        }
        if (value == null) return null;
        for (int i = 0; i < tokens.Count - 3; i++)
        {
            if (K(i) == "word" && V(i) == name && Is(i + 1, ".") && V(i + 2) == member && Is(i + 3, "=")) return null;
        }
        return value;
    }

    Dictionary<string, object> ReadObject(ref int index, int objectDepth)
    {
        if (objectDepth > 8 || index >= tokens.Count || !Is(index, "{")) throw new Exception("Unsupported model configuration.");
        index++;
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        while (index < tokens.Count && !Is(index, "}"))
        {
            FaTok key = tokens[index];
            if ((key.Kind != "word" && key.Kind != "string") || result.ContainsKey(key.Value)) throw new Exception("Nonliteral or duplicate configuration property.");
            index++;
            if (index >= tokens.Count || !Is(index, ":")) throw new Exception("Unsupported configuration property.");
            index++;
            if (index >= tokens.Count) throw new Exception("Incomplete configuration.");
            if (IsStringValue(index)) { result[key.Value] = tokens[index].Value; index++; }
            else if (Is(index, "{")) result[key.Value] = ReadObject(ref index, objectDepth + 1);
            else if (K(index) == "word" && Is(index + 1, ".") && K(index + 2) == "word" && (Is(index + 3, ",") || Is(index + 3, "}")))
            {
                string member = ResolveObjectMember(tokens[index].Value, tokens[index + 2].Value, tokens[index].Start);
                if (member == null) throw new Exception("Nonliteral model configuration.");
                result[key.Value] = member;
                index += 3;
            }
            else if (K(index) == "word" && (Is(index + 1, ",") || Is(index + 1, "}")))
            {
                string constant = ResolveConstantString(tokens[index].Value, tokens[index].Start);
                if (constant == null) throw new Exception("Nonliteral model configuration.");
                result[key.Value] = constant;
                index++;
            }
            else throw new Exception("Nonliteral model configuration.");
            if (index < tokens.Count && Is(index, ",")) index++;
            else if (index >= tokens.Count || !Is(index, "}")) throw new Exception("Unsupported configuration expression.");
        }
        if (index >= tokens.Count) throw new Exception("Unterminated configuration object.");
        index++;
        return result;
    }

    // Older Rayfin clients can declare the model routing in a literal frontend configuration.
    void ReadMappings()
    {
        for (int tokenIndex = 1; tokenIndex < tokens.Count - 2; tokenIndex++)
        {
            if (K(tokenIndex - 1) != "punct" || !CIn(tokenIndex - 1, "{", ",")) continue;
            if (!CIs(tokenIndex, "semanticModels") || (K(tokenIndex) != "word" && K(tokenIndex) != "string")) continue;
            if (K(tokenIndex + 1) != "punct" || !CIs(tokenIndex + 1, ":")) continue;
            if (K(tokenIndex + 2) != "punct" || !CIs(tokenIndex + 2, "{")) continue;
            int objectIndex = tokenIndex + 2;
            try
            {
                Dictionary<string, object> configuration = ReadObject(ref objectIndex, 0);
                foreach (string alias in configuration.Keys)
                {
                    Dictionary<string, object> model = configuration[alias] as Dictionary<string, object>;
                    object workspaceValue, itemValue;
                    Guid workspaceId, itemId;
                    if (string.IsNullOrWhiteSpace(alias) || model == null ||
                        !model.TryGetValue("workspaceId", out workspaceValue) || !model.TryGetValue("itemId", out itemValue) ||
                        !Guid.TryParseExact(workspaceValue as string, "D", out workspaceId) || workspaceId == Guid.Empty ||
                        !Guid.TryParseExact(itemValue as string, "D", out itemId) || itemId == Guid.Empty) continue;
                    modelMappings.Add(new FaModelMapping { Alias = alias, WorkspaceId = workspaceId.ToString(), ModelId = itemId.ToString() });
                }
            }
            catch (Exception) { } // Nonliteral objects do not supply static model IDs.
        }
    }

    // A folded expression keeps the first literal's offset for existing route tracing.
    // Only complete, bounded constant expressions qualify. Never execute app code.
    void FoldLiteralQueries()
    {
        if (src.IndexOf("EVALUATE", StringComparison.OrdinalIgnoreCase) < 0 &&
            src.IndexOf("DEFINE", StringComparison.OrdinalIgnoreCase) < 0) return;
        var consumed = new HashSet<int>();
        var replacements = new List<FaQuery>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!IsStringValue(i) || !QueryHead.IsMatch(V(i))) continue;
            bool array = CIs(i - 1, "[") && K(i - 1) == "punct";
            int open = array ? i - 1 : i;
            if (open > 0 && !CIn(open - 1, "=", ":", "(", ",", "return", "=>")) continue;
            int last = i, length = V(i).Length;
            var pieces = new List<string> { V(i) };
            while (pieces.Count < 512 && length <= 262144 && CIs(last + 1, array ? "," : "+") &&
                K(last + 1) == "punct" && IsStringValue(last + 2))
            {
                last += 2;
                pieces.Add(V(last));
                length += V(last).Length;
            }
            if (pieces.Count < 2 || length > 262144) continue;
            int after = last + 1;
            string separator = "";
            if (array)
            {
                if (CIs(after, ",")) after++;
                if (after != FindClose(open) || !CIs(after + 1, ".") || !CIs(after + 2, "join") ||
                    !CIs(after + 3, "(") || !IsStringValue(after + 4) || V(after + 4).Length > 16 ||
                    !CIs(after + 5, ")")) continue;
                separator = V(after + 4);
                after += 6;
            }
            if (after < tokens.Count && !CIn(after, ";", ",", ")", "}", "]")) continue;
            string text = string.Join(separator, pieces.ToArray()).Trim();
            if (!QueryHead.IsMatch(text) || text.IndexOf('[') < 0 || text.Contains("$" + "{")) continue;
            for (int j = i; j <= last; j += 2) consumed.Add(tokens[j].Start);
            replacements.Add(new FaQuery {
                Start = tokens[i].Start, End = tokens[i].End, Text = text, Evidence = "StaticCandidate",
                Symbol = "composed_" + tokens[i].Start, Construction = array ? "Literal array join" : "Literal concatenation"
            });
            i = last;
        }
        if (replacements.Count > 0)
        {
            queries.RemoveAll(q => consumed.Contains(q.Start));
            queries.AddRange(replacements);
        }
    }

    void BuildTokenIndexes()
    {
        ordered = new List<FaQuery>(queries.OrderBy(q => q.Start));
        for (int tokenIndex = 0; tokenIndex < tokens.Count; tokenIndex++)
        {
            FaTok token = tokens[tokenIndex];
            if (token.Kind != "string" && token.Kind != "template") continue;
            if (tokenIndex >= 2 && !literalTokenByStart.ContainsKey(token.Start)) literalTokenByStart[token.Start] = tokenIndex;
            // Template tokens can contain other query literals and are emitted after their children.
            int low = 0;
            int high = ordered.Count;
            while (low < high)
            {
                int middle = low + ((high - low) >> 1);
                if (ordered[middle].Start < token.Start) low = middle + 1;
                else high = middle;
            }
            List<FaQuery> contained = null;
            for (int queryIndex = low; queryIndex < ordered.Count; queryIndex++)
            {
                FaQuery query = ordered[queryIndex];
                if (query.Start >= token.End) break;
                if (query.End <= token.End)
                {
                    if (contained == null) contained = new List<FaQuery>();
                    contained.Add(query);
                }
            }
            if (contained != null) queriesByToken[tokenIndex] = contained.ToArray();
        }
        int line = 1;
        int lineStart = 0;
        int scanOffset = 0;
        foreach (FaQuery query in ordered)
        {
            while (scanOffset < query.Start)
            {
                int newline = src.IndexOf('\n', scanOffset);
                if (newline < 0 || newline >= query.Start) break;
                line++;
                lineStart = newline + 1;
                scanOffset = lineStart;
            }
            query.Line = line;
            query.Column = query.Start - lineStart + 1;
        }
    }

    void BuildDelimiterIndexes()
    {
        tokenCount = tokens.Count;
        Dictionary<string, Stack<int>> delimiterStacks = new Dictionary<string, Stack<int>>();
        Dictionary<string, Stack<int>> punctStacks = new Dictionary<string, Stack<int>>();
        foreach (string opening in new string[] { "(", "[", "{" })
        {
            delimiterStacks[opening] = new Stack<int>();
            punctStacks[opening] = new Stack<int>();
        }
        Dictionary<string, string> openingByClose = new Dictionary<string, string>();
        openingByClose[")"] = "(";
        openingByClose["]"] = "[";
        openingByClose["}"] = "{";
        for (int index = 0; index < tokenCount; index++)
        {
            FaTok token = tokens[index];
            string value = token.Value;
            if (FaPs.In(value, "connection", "model", "semanticModel")) legacyRouteSites.Add(index);
            if (delimiterStacks.ContainsKey(value))
            {
                delimiterStacks[value].Push(index);
                if (token.Kind == "punct") punctStacks[value].Push(index);
            }
            else if (openingByClose.ContainsKey(value))
            {
                string opening = openingByClose[value];
                if (delimiterStacks[opening].Count > 0) tokenCloseByOpen[delimiterStacks[opening].Pop()] = index;
                if (token.Kind == "punct" && punctStacks[opening].Count > 0) punctCloseByOpen[punctStacks[opening].Pop()] = index;
            }
            if (value.Length > 0 && index + 1 < tokenCount && Is(index + 1, "("))
            {
                List<int> sites;
                if (!callSitesByName.TryGetValue(value, out sites)) { sites = new List<int>(); callSitesByName[value] = sites; }
                sites.Add(index);
            }
        }
        nextRoundOpen = new int[tokenCount + 1];
        nextBraceOpen = new int[tokenCount + 1];
        valueEndByStart = new int[tokenCount + 1];
        nextRoundOpen[tokenCount] = nextBraceOpen[tokenCount] = valueEndByStart[tokenCount] = tokenCount;
        for (int index = tokenCount - 1; index >= 0; index--)
        {
            FaTok token = tokens[index];
            nextRoundOpen[index] = Is(index, "(") ? index : nextRoundOpen[index + 1];
            nextBraceOpen[index] = Is(index, "{") ? index : nextBraceOpen[index + 1];
            if (token.Kind == "punct" && FaPs.In(token.Value, ",", ";", ")", "]", "}")) valueEndByStart[index] = index;
            else if (token.Kind == "punct" && FaPs.In(token.Value, "(", "[", "{"))
            {
                int close;
                valueEndByStart[index] = punctCloseByOpen.TryGetValue(index, out close) ? valueEndByStart[close + 1] : tokenCount;
            }
            else valueEndByStart[index] = valueEndByStart[index + 1];
        }
    }

    List<int> CallSites(string name)
    {
        List<int> sites;
        return callSitesByName.TryGetValue(name, out sites) ? sites : new List<int>();
    }

    FaArg[] ArgumentRanges(int opening)
    {
        FaArg[] cached;
        if (argumentRangesByOpen.TryGetValue(opening, out cached)) return cached;
        List<FaArg> arguments = new List<FaArg>();
        int argumentStart = opening + 1;
        int round = 0, square = 0, curly = 0;
        for (int cursor = argumentStart; cursor < tokenCount; cursor++)
        {
            string value = tokens[cursor].Value;
            if (Is(cursor, "(")) round++;
            else if (Is(cursor, ")"))
            {
                if (round == 0 && square == 0 && curly == 0)
                {
                    arguments.Add(new FaArg { Start = argumentStart, End = cursor });
                    break;
                }
                round--;
            }
            else if (Is(cursor, "[")) square++;
            else if (Is(cursor, "]")) square--;
            else if (Is(cursor, "{")) curly++;
            else if (Is(cursor, "}")) curly--;
            else if (Is(cursor, ",") && round == 0 && square == 0 && curly == 0)
            {
                arguments.Add(new FaArg { Start = argumentStart, End = cursor });
                argumentStart = cursor + 1;
            }
        }
        FaArg[] result = arguments.ToArray();
        argumentRangesByOpen[opening] = result;
        return result;
    }

    void BuildAliasVariablesAndFunctions()
    {
        for (int tokenIndex = 0; tokenIndex < tokens.Count - 2; tokenIndex++)
        {
            if (K(tokenIndex) != "word" || !Is(tokenIndex + 1, "=") || !IsStringValue(tokenIndex + 2) || !IdentifierValue.IsMatch(V(tokenIndex + 2))) continue;
            aliasVariables[tokens[tokenIndex].Value] = tokens[tokenIndex + 2].Value;
        }
        for (int tokenIndex = 0; tokenIndex < tokens.Count - 4; tokenIndex++)
        {
            if (!Is(tokenIndex, "function") || K(tokenIndex + 1) != "word") continue;
            int openParenthesis = nextRoundOpen[tokenIndex + 2];
            if (openParenthesis >= tokens.Count) continue;
            int closeParenthesis;
            if (!tokenCloseByOpen.TryGetValue(openParenthesis, out closeParenthesis)) continue;
            int openBrace = nextBraceOpen[closeParenthesis + 1];
            if (openBrace >= tokens.Count) continue;
            int closeBrace;
            if (!tokenCloseByOpen.TryGetValue(openBrace, out closeBrace)) continue;
            List<string> parameters = new List<string>();
            for (int index = openParenthesis + 1; index < closeParenthesis; index++)
            {
                if (tokens[index].Kind == "word") parameters.Add(tokens[index].Value);
            }
            FaRange range = new FaRange();
            range.Name = tokens[tokenIndex + 1].Value;
            range.Start = tokens[tokenIndex].Start;
            range.End = tokens[closeBrace].End;
            range.OpenIndex = openBrace;
            range.CloseIndex = closeBrace;
            range.ParameterOpen = openParenthesis;
            range.Parameters = parameters.ToArray();
            functionRanges.Add(range);
        }
        for (int tokenIndex = 0; tokenIndex < tokens.Count - 6; tokenIndex++)
        {
            if (K(tokenIndex) != "word" || !Is(tokenIndex + 1, "=")) continue;
            int parameterOpen = tokenIndex + 2;
            if (!Is(parameterOpen, "(")) continue;
            int parameterClose;
            if (!tokenCloseByOpen.TryGetValue(parameterOpen, out parameterClose)) parameterClose = -1;
            if (parameterClose < 0 || parameterClose + 2 >= tokens.Count || !Is(parameterClose + 1, "=>")) continue;
            int bodyOpen = parameterClose + 2;
            if (!(Is(bodyOpen, "(") || Is(bodyOpen, "{") || Is(bodyOpen, "["))) continue;
            int bodyClose;
            if (!tokenCloseByOpen.TryGetValue(bodyOpen, out bodyClose)) continue;
            List<string> parameters = new List<string>();
            for (int index = parameterOpen + 1; index < parameterClose; index++)
            {
                if (tokens[index].Kind == "word") parameters.Add(tokens[index].Value);
            }
            FaRange range = new FaRange();
            range.Name = tokens[tokenIndex].Value;
            range.Start = tokens[tokenIndex].Start;
            range.End = tokens[bodyClose].End;
            range.OpenIndex = bodyOpen;
            range.CloseIndex = bodyClose;
            range.ParameterOpen = parameterOpen;
            range.Parameters = parameters.ToArray();
            functionRanges.Add(range);
        }
    }

    static readonly Regex ConstantTable = new Regex(@"^'[^'\r\n]+'$", RegexOptions.CultureInvariant);
    static readonly Regex FieldName = new Regex(@"^[^\[\]'""\r\n]{1,100}$", RegexOptions.CultureInvariant);
    static readonly Regex InterpolatedName = new Regex(@"\$\{\s*([A-Za-z_$][\w$]*)\s*[(}]", RegexOptions.CultureInvariant);
    static readonly Regex CalledName = new Regex(@"(?<![\w$.])([A-Za-z_$][\w$]*)\s*\(", RegexOptions.CultureInvariant);
    static readonly Regex TrimmedName = new Regex(@"\$\{\s*([A-Za-z_$][\w$]*)\.trim\(\)\s*\}", RegexOptions.CultureInvariant);
    static readonly Regex WholeTableQuery = new Regex(@"^\s*EVALUATE\s+(?:'(?<table>[^'\r\n]+)'|(?<table>[A-Za-z_]\w*))\s*(?:ORDER\s+BY\b[\s\S]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex HelperConstant = new Regex(@"^(?<helper>[A-Za-z_$][\w$]*)\(\s*(?<argument>`[^`$\\]*`|'[^'\\]*'|""[^""\\]*"")\s*\)$", RegexOptions.CultureInvariant);
    static readonly Regex SingleName = new Regex(@"^[A-Za-z_$][\w$]*$", RegexOptions.CultureInvariant);
    static readonly Regex QuotedTemplateArgument = new Regex(@"\(\s*`([^`$\\""]*)`\s*\)", RegexOptions.CultureInvariant);
    static readonly Regex ExpressionHead = new Regex(@"^\s*([A-Za-z_$][\w$]*)", RegexOptions.CultureInvariant);
    static readonly Regex UpperName = new Regex(@"^[A-Z][A-Z0-9_.]*$", RegexOptions.CultureInvariant);
    static readonly Regex BodyPiece = new Regex(@"(?<![\w.])[A-Z][A-Z0-9.]{2,}\s*\(|(?<![\w'\]])\[[A-Za-z_][^\]]*\]", RegexOptions.CultureInvariant);
    static readonly HashSet<string> IgnoredNames = new HashSet<string>(new string[] { "if", "for", "while", "switch", "catch", "function", "return", "typeof", "new", "await", "void", "String", "Number", "Boolean", "Math", "Object", "JSON", "Array", "Date", "parseInt", "parseFloat", "isNaN", "isFinite", "encodeURIComponent", "BigInt", "Set", "Map", "WeakMap", "WeakSet", "Error", "RegExp", "Symbol", "Promise", "Intl" }, StringComparer.Ordinal);

    Dictionary<string, string> tableConstants = new Dictionary<string, string>(StringComparer.Ordinal);
    SortedSet<string> fieldCatalog = new SortedSet<string>(StringComparer.Ordinal);
    List<string[]> columnAliases = new List<string[]>();
    HashSet<string> parameterNames = new HashSet<string>(StringComparer.Ordinal);
    Dictionary<string, int> inlineBindingCounts = new Dictionary<string, int>(StringComparer.Ordinal);
    Dictionary<int, int> inlineEnclosingOpen = new Dictionary<int, int>();
    List<int> inlineSites = new List<int>();
    HashSet<int> inlineDeclarators = new HashSet<int>();
    HashSet<string> inlineNeeded = new HashSet<string>(StringComparer.Ordinal);
    List<FaImport> moduleImports = new List<FaImport>();
    Dictionary<string, string> moduleExports = new Dictionary<string, string>(StringComparer.Ordinal);
    Dictionary<int, string> declarationKeyword = new Dictionary<int, string>();
    Dictionary<int, int> compositionDeclarations = new Dictionary<int, int>();
    Dictionary<string, List<int>> literalReplacementSites = new Dictionary<string, List<int>>(StringComparer.Ordinal);
    Dictionary<string, FaBinding> inlineBindings = new Dictionary<string, FaBinding>(StringComparer.Ordinal);

    FaCatalog Run()
    {
        ReadCode(false);
        BuildDelimiterIndexes();
        if (FaOptions.Improved) FoldLiteralQueries();
        BuildTokenIndexes();
        BuildAliasVariablesAndFunctions();
        ReadMappings();
        ReadColumnAliases();
        nameDeclarations = null; // rebuilt once inline declarators are known
        bool configOnly = !requireBindings && modelMappings.Count == 0 && !ordered.Any(q => !string.Equals(q.Evidence, "ConfigExpression", StringComparison.Ordinal)) && !ConnectionWords.IsMatch(src);
        if (configOnly) return ConfigOnlyCatalog();
        if (FaOptions.Improved) BuildAliasEntries();
        BuildConstants();
        DiscoverInlineBindings();
        BuildScopes();
        if (FaOptions.Improved)
        {
            FindComposedRows();
            FindLiteralTableReplacements();
            FindFilledPlaceholders();
            FindWholeTableResultColumns();
        }
        ExpandInlineQueries();
        if (FaOptions.Improved) ClassifyValueExpressions();
        BuildDiagnostics();
        BuildOwners();
        AddWrapperRoutes();
        AddConnectionRoutes();
        ApplyAliasHeuristics();
        FaCatalog catalog = new FaCatalog();
        catalog.Queries = ordered;
        catalog.ModelMappings = modelMappings;
        catalog.ColumnAliases = columnAliases;
        catalog.ScriptReferences = references;
        catalog.Constants = tableConstants;
        catalog.FieldCatalog = new List<string>(fieldCatalog);
        catalog.Imports = moduleImports;
        catalog.Exports = moduleExports;
        catalog.Bindings = inlineBindings;
        catalog.ShadowedNames = new List<string>(inlineBindingCounts.Keys);
        catalog.ShadowedNames.AddRange(parameterNames);
        return catalog;
    }

    // Standalone configuration strings need no call graph; imported providers can request the full catalog later.
    FaCatalog ConfigOnlyCatalog()
    {
        Dictionary<string, List<string>> routesByOwner = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (FaQuery query in ordered)
        {
            FaOrderedSet aliases = new FaOrderedSet();
            int prefixStart = Math.Max(0, query.Start - 500);
            string prefix = src.Substring(prefixStart, query.Start - prefixStart);
            MatchCollection wrapperMatches = WrapperCall.Matches(prefix);
            if (wrapperMatches.Count > 0) aliases.Add(wrapperMatches[wrapperMatches.Count - 1].Groups["route"].Value);
            FaRange ownerRange = null;
            foreach (FaRange range in functionRanges)
            {
                if (range.Start <= query.Start && range.End >= query.Start && (ownerRange == null || range.End - range.Start < ownerRange.End - ownerRange.Start)) ownerRange = range;
            }
            string owner = ownerRange != null ? ownerRange.Name : query.Symbol;
            int literalIndex;
            if (ownerRange == null && literalTokenByStart.TryGetValue(query.Start, out literalIndex))
            {
                if (Is(literalIndex - 1, "=") && K(literalIndex - 2) == "word") owner = tokens[literalIndex - 2].Value;
            }
            if (owner.Length > 0 && !owner.StartsWith("query_", StringComparison.OrdinalIgnoreCase))
            {
                List<string> routes;
                if (!routesByOwner.TryGetValue(owner, out routes))
                {
                    routes = new List<string>();
                    string ownerPattern = @"(?<![\w$])" + Regex.Escape(owner) + @"(?![\w$])\s*\(\s*[""'](?<route>[a-zA-Z_$][\w$]*)[""']\s*,";
                    foreach (Match call in Regex.Matches(src, ownerPattern)) routes.Add(call.Groups["route"].Value);
                    routesByOwner[owner] = routes;
                }
                foreach (string route in routes) aliases.Add(route);
            }
            query.ConnectionAliases = FaPs.SortedIgnoreCase(aliases.Items);
            query.UnexpandedSource = "";
        }
        FaCatalog catalog = new FaCatalog();
        catalog.Queries = ordered;
        catalog.ScriptReferences = references;
        catalog.ColumnAliases = columnAliases;
        catalog.BindingsDeferred = true;
        catalog.DeferredSource = src;
        return catalog;
    }

    static readonly Regex CatalogObject = new Regex(@"\{[^{}]{0,1200}?\}", RegexOptions.CultureInvariant);
    static readonly Regex CatalogSource = new Regex(@"(?<![\w$])sourceColumnRef\s*:\s*(?<q>[`""'])(?<ref>(?:(?!\k<q>)[^\\$])*)\k<q>", RegexOptions.CultureInvariant);
    static readonly Regex CatalogColumn = new Regex(@"(?<![\w$])columnRef\s*:\s*(?<q>[`""'])(?<ref>(?:(?!\k<q>)[^\\$])*)\k<q>", RegexOptions.CultureInvariant);
    static readonly Regex ColumnReference = new Regex(@"^\s*(?:'(?<table>(?:[^']|'')+)'|(?<table>[\w .&()|,-]+?))\s*\[(?<name>(?:[^\]]|\]\])+)\]\s*$", RegexOptions.CultureInvariant);

    // Report catalogs pair the table and column names a query uses (`sourceColumnRef`) with the model object that
    // carries them (`columnRef`); the dependency stage uses a pair only when exactly one target exists in the model.
    void ReadColumnAliases()
    {
        if (src.IndexOf("sourceColumnRef", StringComparison.Ordinal) < 0 || src.IndexOf("columnRef", StringComparison.Ordinal) < 0) return;
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match item in CatalogObject.Matches(src))
        {
            Match from = CatalogSource.Match(item.Value);
            Match to = CatalogColumn.Match(item.Value);
            if (!from.Success || !to.Success) continue;
            Match fromParts = ColumnReference.Match(from.Groups["ref"].Value);
            Match toParts = ColumnReference.Match(to.Groups["ref"].Value);
            if (!fromParts.Success || !toParts.Success) continue;
            string[] pair = new string[]
            {
                fromParts.Groups["table"].Value.Replace("''", "'"), fromParts.Groups["name"].Value.Replace("]]", "]"),
                toParts.Groups["table"].Value.Replace("''", "'"), toParts.Groups["name"].Value.Replace("]]", "]")
            };
            if (seen.Add(string.Join("\0", pair))) columnAliases.Add(pair);
        }
    }

    // Resolve `${name}` table interpolations only for names bound exactly once to a quoted table identifier.
    void BuildConstants()
    {
        Dictionary<string, int> assignmentCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        Dictionary<string, string> constantCandidates = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> candidateOrder = new List<string>();
        for (int tokenIndex = 0; tokenIndex < tokens.Count - 2; tokenIndex++)
        {
            if (K(tokenIndex) != "word" || !Is(tokenIndex + 1, "=")) continue;
            string name = tokens[tokenIndex].Value;
            int count;
            assignmentCounts[name] = 1 + (assignmentCounts.TryGetValue(name, out count) ? count : 0);
            if (K(tokenIndex + 2) == "string" && ConstantTable.IsMatch(tokens[tokenIndex + 2].Value))
            {
                if (!constantCandidates.ContainsKey(name)) candidateOrder.Add(name);
                constantCandidates[name] = tokens[tokenIndex + 2].Value;
            }
        }
        foreach (FaRange range in functionRanges)
        {
            foreach (string parameter in range.Parameters) parameterNames.Add(parameter);
        }
        foreach (string name in candidateOrder)
        {
            if (assignmentCounts[name] == 1 && !parameterNames.Contains(name)) tableConstants[name] = constantCandidates[name];
        }
        // Field names declared in static `{ field: "Name" }` catalogs; used only to expand runtime-selected columns.
        for (int tokenIndex = 0; tokenIndex < tokens.Count - 2; tokenIndex++)
        {
            if ((K(tokenIndex) == "word" || K(tokenIndex) == "string") && CIs(tokenIndex, "field") &&
                Is(tokenIndex + 1, ":") && K(tokenIndex + 2) == "string" && FieldName.IsMatch(tokens[tokenIndex + 2].Value))
            {
                fieldCatalog.Add(tokens[tokenIndex + 2].Value);
            }
        }
    }

    FaSpecifiers ReadInlineSpecifiers(int open)
    {
        List<FaSpecifier> items = new List<FaSpecifier>();
        int cursor = open + 1;
        while (cursor < tokens.Count && !Is(cursor, "}"))
        {
            FaTok current = tokens[cursor];
            if (Is(cursor, ",")) { cursor++; continue; }
            if (current.Kind != "word" && current.Kind != "string") return null;
            string alias = current.Value;
            if (cursor + 2 < tokens.Count && K(cursor + 1) == "word" && CIs(cursor + 1, "as"))
            {
                alias = tokens[cursor + 2].Value;
                cursor += 2;
            }
            items.Add(new FaSpecifier { Name = current.Value, Alias = alias });
            cursor++;
        }
        if (cursor >= tokens.Count) return null;
        return new FaSpecifiers { Items = items, Close = cursor };
    }

    bool TestInlineLiteralEnd(int index)
    {
        if (index >= tokens.Count) return true;
        FaTok next = tokens[index];
        return FaPs.In(next.Value, ",", ";", "}", ")") ||
            ((next.Kind == "word" || next.Kind == "string" || next.Kind == "template") && !FaPs.CIn(next.Value, "in", "of", "instanceof"));
    }

    // Parameter slots of a function whose `(` is token open. A slot is the parameter name, or '' for a destructuring
    // pattern or rest parameter (its names are then simply left as runtime expressions); defaults are skipped.
    FaInlineParameters GetInlineParameters(int open)
    {
        List<string> slots = new List<string>();
        int level = 0;
        int cursor = open + 1;
        bool atStart = true;
        while (cursor < tokens.Count)
        {
            FaTok current = tokens[cursor];
            if (current.Kind == "punct")
            {
                if (FaPs.In(current.Value, "(", "[", "{")) level++;
                else if (FaPs.In(current.Value, ")", "]", "}"))
                {
                    if (level == 0)
                    {
                        if (!Is(cursor, ")")) return null;
                        return new FaInlineParameters { Parameters = slots.ToArray(), Close = cursor };
                    }
                    level--;
                }
                else if (Is(cursor, ",") && level == 0) { atStart = true; cursor++; continue; }
            }
            if (atStart)
            {
                atStart = false;
                string nextValue = cursor + 1 < tokens.Count ? tokens[cursor + 1].Value : "";
                slots.Add(current.Kind == "word" && FaPs.In(nextValue, ",", ")", "=") ? current.Value : "");
            }
            cursor++;
        }
        return null;
    }

    // A template's interpolation tokens are emitted before the template token, so find the literal by where it
    // starts in the source (the first non-space character after the preceding token) instead of by token offset.
    int FindInlineLiteral(int previousIndex)
    {
        int expectedStart = tokens[previousIndex].End;
        while (expectedStart < src.Length && char.IsWhiteSpace(src[expectedStart])) expectedStart++;
        if (expectedStart >= src.Length || (src[expectedStart] != '"' && src[expectedStart] != '\'' && src[expectedStart] != '`')) return -1;
        int index;
        if (literalTokenByStart.TryGetValue(expectedStart, out index))
        {
            if (index > previousIndex && index <= previousIndex + 4000) return index;
        }
        return -1;
    }

    // Index of the literal token returned by a function body or arrow body that starts at token start.
    int GetInlineArrowLiteral(int start)
    {
        if (start >= tokens.Count) return -1;
        int direct = FindInlineLiteral(start - 1);
        if (direct >= 0)
        {
            if (TestInlineLiteralEnd(direct + 1)) return direct;
            return -1;
        }
        if (Is(start, "("))
        {
            int literalIndex = FindInlineLiteral(start);
            if (literalIndex >= 0 && literalIndex + 1 < tokens.Count && Is(literalIndex + 1, ")")) return literalIndex;
            return -1;
        }
        if (Is(start, "{") && start + 1 < tokens.Count && CIs(start + 1, "return"))
        {
            int literalIndex = FindInlineLiteral(start + 1);
            if (literalIndex >= 0)
            {
                int after = literalIndex + 1;
                if (after < tokens.Count && Is(after, ";")) after++;
                if (after < tokens.Count && Is(after, "}")) return literalIndex;
            }
        }
        return -1;
    }

    // Visibility is stored as source positions (the declaring block's span), so expansion needs no token access.
    void SetInlineBinding(int nameIndex, string kind, string[] parameters, string text, Dictionary<string, string> locals, int bodyPosition)
    {
        int open = inlineEnclosingOpen[nameIndex];
        int scopeStart = 0;
        int scopeEnd = -1;
        if (open >= 0)
        {
            int close;
            if (!punctCloseByOpen.TryGetValue(open, out close)) return;
            scopeStart = tokens[open].Start;
            scopeEnd = tokens[close].End;
        }
        FaBinding binding = new FaBinding();
        binding.Kind = kind;
        binding.Parameters = parameters;
        binding.Text = text;
        binding.Locals = locals;
        binding.Position = bodyPosition >= 0 ? bodyPosition : tokens[nameIndex].Start;
        binding.ScopeStart = scopeStart;
        binding.ScopeEnd = scopeEnd;
        binding.Home = null;
        binding.NameIndex = nameIndex;
        string bindingName = tokens[nameIndex].Value;
        FaBinding existing;
        if (FaOptions.Improved && inlineBindings.TryGetValue(bindingName, out existing))
        {
            while (existing.Next != null) existing = existing.Next;
            existing.Next = binding;
        }
        else inlineBindings[bindingName] = binding;
    }

    void RegisterInlineBinding(int nameIndex, string[] parameters, int literalIndex)
    {
        SetInlineBinding(nameIndex, parameters == null ? "Constant" : "Function", parameters, tokens[literalIndex].Value, null, -1);
    }

    // A function with logic before its return (guards, local constants, conditional returns): its DAX contribution is
    // every template returned at its top level, plus quoted strings that read as DAX, which includes both branches of a
    // conditional. Local constants declared in the body are kept so `${local}` inside the returned text can be expanded.
    FaBinding GetInlineBodyBinding(int open, int close)
    {
        List<FaTok> candidates = new List<FaTok>();
        int paren = 0;
        for (int index = open + 1; index < close; index++)
        {
            FaTok current = tokens[index];
            if (current.Kind == "punct")
            {
                if (FaPs.In(current.Value, "(", "[")) paren++;
                else if (FaPs.In(current.Value, ")", "]")) paren--;
                continue;
            }
            if (current.Kind != "word" || !string.Equals(current.Value, "return", StringComparison.Ordinal) || paren != 0) continue;
            int level = 0;
            int end = index + 1;
            while (end < close)
            {
                FaTok scan = tokens[end];
                if (scan.Kind == "punct")
                {
                    if (FaPs.In(scan.Value, "(", "[", "{")) level++;
                    else if (FaPs.In(scan.Value, ")", "]", "}")) { if (level == 0) break; level--; }
                    else if (Is(end, ";") && level == 0) break;
                }
                else if ((scan.Kind == "string" || scan.Kind == "template") && level == 0) candidates.Add(scan);
                end++;
            }
            index = end - 1;
        }
        // Interpolation tokens precede their template, so a literal inside another literal's span is not top level.
        List<string> pieces = new List<string>();
        FaTok last = null;
        foreach (FaTok candidate in candidates.OrderBy(c => c.Start))
        {
            if (last != null && candidate.Start >= last.Start && candidate.End <= last.End) continue;
            last = candidate;
            if (candidate.Kind == "template" || BodyPiece.IsMatch(candidate.Value)) pieces.Add(candidate.Value);
        }
        if (pieces.Count == 0) return null;
        Dictionary<string, string> locals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> ambiguous = new HashSet<string>(StringComparer.Ordinal);
        int braces = 0;
        int parentheses = 0;
        for (int index = open + 1; index < close - 1; index++)
        {
            FaTok current = tokens[index];
            if (current.Kind == "punct")
            {
                if (Is(index, "{")) braces++;
                else if (Is(index, "}")) braces--;
                else if (FaPs.In(current.Value, "(", "[")) parentheses++;
                else if (FaPs.In(current.Value, ")", "]")) parentheses--;
                continue;
            }
            if (current.Kind != "word" || braces != 0 || parentheses != 0 || !Is(index + 1, "=")) continue;
            if (!CIn(index - 1, "const", "let", "var") && !Is(index - 1, ",")) continue;
            int literalIndex = FindInlineLiteral(index + 1);
            if (literalIndex < 0 || !TestInlineLiteralEnd(literalIndex + 1)) continue;
            if (locals.ContainsKey(current.Value)) ambiguous.Add(current.Value);
            else locals[current.Value] = tokens[literalIndex].Value;
        }
        foreach (string name in ambiguous) locals.Remove(name);
        FaBinding body = new FaBinding();
        body.Text = string.Join(" ", pieces.ToArray());
        body.Locals = locals;
        return body;
    }

    void RegisterInlineFunction(int nameIndex, string[] parameters, int bodyStart)
    {
        // Names inside a function's text are resolved from inside its body, so its own locals and parameters shadow outer names.
        int bodyPosition = FaOptions.Improved ? tokens[bodyStart].Start : -1;
        int literalIndex = GetInlineArrowLiteral(bodyStart);
        if (literalIndex >= 0)
        {
            SetInlineBinding(nameIndex, "Function", parameters, tokens[literalIndex].Value, null, bodyPosition);
            return;
        }
        int close;
        if (!Is(bodyStart, "{") || !punctCloseByOpen.TryGetValue(bodyStart, out close)) return;
        FaBinding body = GetInlineBodyBinding(bodyStart, close);
        if (body == null) return;
        SetInlineBinding(nameIndex, "Function", parameters, body.Text, body.Locals, bodyPosition);
    }

    // Inline template interpolations that name a string/template constant or a function that only returns a template,
    // so the dependency stage sees the DAX they contribute. A name qualifies only when it is bound exactly once in the
    // bundle, is never a parameter, and the usage sits inside the block that declares it; anything else stays opaque.
    void DiscoverInlineBindings()
    {
        // Only names used as `${name}` or `${name(...)}` can be inlined, which keeps the token pass cheap on large bundles.
        // ES module imports and exports let a template in one script file use constants and helpers defined in another.
        for (int tokenIndex = 0; tokenIndex < tokens.Count; tokenIndex++)
        {
            FaTok token = tokens[tokenIndex];
            if (FaOptions.Improved && token.Kind == "word" && IsLiteralReplacementQuery(tokenIndex) &&
                !literalReplacementSites.ContainsKey(token.Value))
            {
                literalReplacementSites.Add(token.Value, new List<int>());
            }
            if (token.Kind == "template")
            {
                if (token.Value.IndexOf("${", StringComparison.Ordinal) < 0) continue;
                foreach (Match usage in InterpolatedName.Matches(token.Value)) inlineNeeded.Add(usage.Groups[1].Value);
                // Calls inside larger expressions are registered too, so the diagnostics can say whether the helper is inlinable.
                foreach (Match usage in CalledName.Matches(token.Value)) inlineNeeded.Add(usage.Groups[1].Value);
                if (FaOptions.Improved) foreach (Match usage in TrimmedName.Matches(token.Value)) inlineNeeded.Add(usage.Groups[1].Value);
            }
            else if (token.Kind == "word" && (CIs(tokenIndex, "import") || CIs(tokenIndex, "export")) && tokenIndex + 2 < tokens.Count)
            {
                if (Is(tokenIndex + 1, "{"))
                {
                    FaSpecifiers specifiers = ReadInlineSpecifiers(tokenIndex + 1);
                    if (specifiers == null) continue;
                    if (CIs(tokenIndex, "export"))
                    {
                        foreach (FaSpecifier item in specifiers.Items) { moduleExports[item.Alias] = item.Name; inlineNeeded.Add(item.Name); }
                    }
                    else if (specifiers.Close + 2 < tokens.Count && CIs(specifiers.Close + 1, "from") && K(specifiers.Close + 2) == "string")
                    {
                        foreach (FaSpecifier item in specifiers.Items) moduleImports.Add(new FaImport { Local = item.Alias, Name = item.Name, From = tokens[specifiers.Close + 2].Value });
                    }
                }
                else if (CIs(tokenIndex, "export") && CIn(tokenIndex + 1, "const", "let", "var", "function", "class") && K(tokenIndex + 2) == "word")
                {
                    moduleExports[tokens[tokenIndex + 2].Value] = tokens[tokenIndex + 2].Value;
                    inlineNeeded.Add(tokens[tokenIndex + 2].Value);
                }
            }
        }
        if (FaOptions.Improved)
        {
            // `const yBe=ej`: the target of an alias must be tracked too.
            for (int pass = 0; pass < 3; pass++)
            {
                bool added = false;
                for (int i = 1; i < tokens.Count - 3; i++)
                {
                    if (tokens[i].Kind == "word" && inlineNeeded.Contains(tokens[i].Value) && Is(i + 1, "=") && K(i + 2) == "word" &&
                        In(i + 3, ",", ";", "}") && (CIn(i - 1, "const", "let", "var") || Is(i - 1, ",")) && inlineNeeded.Add(tokens[i + 2].Value)) added = true;
                }
                if (!added) break;
            }
        }
        if (inlineNeeded.Count > 0 || literalReplacementSites.Count > 0)
        {
            int inlineTokenCount = tokens.Count;
            Stack<int> inlineBlockStack = new Stack<int>();
            // Minified code declares most names in comma-separated lists (`const a=1,b="x",c=t=>...`), so a `,name=` at
            // the level of an open const/let/var statement is a declaration too.
            Stack<FaDeclFrame> declarationStack = new Stack<FaDeclFrame>();
            int parenDepth = 0, bracketDepth = 0, braceDepth = 0;
            for (int tokenIndex = 0; tokenIndex < inlineTokenCount; tokenIndex++)
            {
                FaTok token = tokens[tokenIndex];
                if (token.Kind == "punct")
                {
                    string tokenValue = token.Value;
                    if (tokenValue == "{") { inlineBlockStack.Push(tokenIndex); braceDepth++; }
                    else if (tokenValue == "}")
                    {
                        if (inlineBlockStack.Count > 0) inlineBlockStack.Pop();
                        braceDepth--;
                        while (declarationStack.Count > 0 && declarationStack.Peek().Brace > braceDepth) declarationStack.Pop();
                    }
                    else if (tokenValue == "(") parenDepth++;
                    else if (tokenValue == ")")
                    {
                        parenDepth--;
                        while (declarationStack.Count > 0 && declarationStack.Peek().Paren > parenDepth) declarationStack.Pop();
                    }
                    else if (tokenValue == "[") bracketDepth++;
                    else if (tokenValue == "]")
                    {
                        bracketDepth--;
                        while (declarationStack.Count > 0 && declarationStack.Peek().Bracket > bracketDepth) declarationStack.Pop();
                    }
                    else if (tokenValue == ";" && declarationStack.Count > 0)
                    {
                        FaDeclFrame top = declarationStack.Peek();
                        if (top.Paren == parenDepth && top.Bracket == bracketDepth && top.Brace == braceDepth) declarationStack.Pop();
                    }
                }
                else if (token.Kind == "word")
                {
                    string tokenText = token.Value;
                    List<int> replacementSites;
                    bool trackedReplacement = literalReplacementSites.TryGetValue(tokenText, out replacementSites);
                    if (trackedReplacement) replacementSites.Add(tokenIndex);
                    bool isDeclarator = false;
                    string declaratorKeyword = null;
                    if (tokenText == "const" || tokenText == "let" || tokenText == "var")
                    {
                        declarationStack.Push(new FaDeclFrame { Paren = parenDepth, Bracket = bracketDepth, Brace = braceDepth, Keyword = tokenText });
                    }
                    else if (declarationStack.Count > 0 && tokenIndex > 0 && tokenIndex + 1 < inlineTokenCount &&
                        Is(tokenIndex - 1, ",") && Is(tokenIndex + 1, "="))
                    {
                        FaDeclFrame top = declarationStack.Peek();
                        if (top.Paren == parenDepth && top.Bracket == bracketDepth && top.Brace == braceDepth)
                        {
                            isDeclarator = true;
                            declaratorKeyword = top.Keyword;
                            inlineDeclarators.Add(tokenIndex);
                        }
                    }
                    if (tokenIndex > 0 && inlineNeeded.Contains(tokenText))
                    {
                        if (isDeclarator || CIn(tokenIndex - 1, "const", "let", "var", "function", "class") ||
                            (tokenIndex >= 2 && Is(tokenIndex - 1, "(") && CIs(tokenIndex - 2, "catch")) ||
                            (tokenIndex + 1 < inlineTokenCount && Is(tokenIndex + 1, "=>")))
                        {
                            int count;
                            inlineBindingCounts[tokenText] = 1 + (inlineBindingCounts.TryGetValue(tokenText, out count) ? count : 0);
                            inlineEnclosingOpen[tokenIndex] = inlineBlockStack.Count > 0 ? inlineBlockStack.Peek() : -1;
                            inlineSites.Add(tokenIndex);
                            if (isDeclarator) declarationKeyword[tokenIndex] = declaratorKeyword;
                            else if (CIn(tokenIndex - 1, "const", "let", "var", "function", "class")) declarationKeyword[tokenIndex] = tokens[tokenIndex - 1].Value;
                        }
                    }
                    if (FaOptions.Improved && Is(tokenIndex + 1, "="))
                    {
                        if ((CIs(tokenIndex - 1, "const") || declaratorKeyword == "const") &&
                            (Is(tokenIndex + 2, "[") || (K(tokenIndex + 2) == "word" && Is(tokenIndex + 3, "=>"))))
                        {
                            compositionDeclarations[tokenIndex] = inlineBlockStack.Count > 0 ? inlineBlockStack.Peek() : -1;
                        }
                        else if (trackedReplacement && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0 &&
                            (CIn(tokenIndex - 1, "const", "var") || FaPs.CIn(declaratorKeyword, "const", "var")) &&
                            IsPlainJsLiteral(tokenIndex + 2))
                        {
                            compositionDeclarations[tokenIndex] = -1;
                        }
                    }
                }
            }
        }
        foreach (int tokenIndex in inlineSites)
        {
            FaTok token = tokens[tokenIndex];
            if (tokenIndex >= tokens.Count - 3) continue;
            if (!FaOptions.Improved && (inlineBindingCounts[token.Value] != 1 || parameterNames.Contains(token.Value))) continue;
            if (CIs(tokenIndex - 1, "function") && Is(tokenIndex + 1, "("))
            {
                FaInlineParameters parsed = GetInlineParameters(tokenIndex + 1);
                if (parsed != null && parsed.Close + 1 < tokens.Count && Is(parsed.Close + 1, "{"))
                {
                    RegisterInlineFunction(tokenIndex, parsed.Parameters, parsed.Close + 1);
                }
            }
            else if ((CIn(tokenIndex - 1, "const", "let", "var") || inlineDeclarators.Contains(tokenIndex)) && Is(tokenIndex + 1, "="))
            {
                int valueIndex = tokenIndex + 2;
                int literalIndex = FindInlineLiteral(tokenIndex + 1);
                if (literalIndex >= 0)
                {
                    if (TestInlineLiteralEnd(literalIndex + 1)) RegisterInlineBinding(tokenIndex, null, literalIndex);
                }
                else if (Is(valueIndex, "("))
                {
                    FaInlineParameters parsed = GetInlineParameters(valueIndex);
                    if (parsed != null && parsed.Close + 2 < tokens.Count && Is(parsed.Close + 1, "=>"))
                    {
                        RegisterInlineFunction(tokenIndex, parsed.Parameters, parsed.Close + 2);
                    }
                }
                else if (K(valueIndex) == "word" && valueIndex + 2 < tokens.Count && Is(valueIndex + 1, "=>"))
                {
                    RegisterInlineFunction(tokenIndex, new string[] { tokens[valueIndex].Value }, valueIndex + 2);
                }
                else if (FaOptions.Improved && K(valueIndex) == "word" && In(valueIndex + 1, ",", ";", "}"))
                {
                    aliasSites.Add(tokenIndex);
                }
            }
        }
        if (FaOptions.Improved)
        {
            ResolveBindingAliases();
            CollectExclusions();
        }
    }

    static readonly Regex ColumnProjection = new Regex(
        @"^\s*(?<list>[A-Za-z_$][\w$]*)\s*\.map\(\s*\(\s*\{\s*label\s*:\s*(?<label>[A-Za-z_$][\w$]*)\s*,\s*field\s*:\s*(?<field>[A-Za-z_$][\w$]*)\s*\}\s*\)\s*=>\s*`""\$\{\k<label>\}""\s*,\s*'(?<table>[\w .&()-]+)'\s*\[\$\{\k<field>\}\]`\s*\)\.join\(\s*(?<quote>['""`])\s*,\s*\k<quote>\s*\)\s*$",
        RegexOptions.CultureInvariant);
    static readonly Regex ReadOnlyLabelMap = new Regex(
        @"^\(\s*\{\s*label\s*:\s*(?<label>[A-Za-z_$][\w$]*)\s*\}\s*\)\s*=>\s*\[\s*\k<label>\s*,\s*[A-Za-z_$][\w$]*\[\k<label>\]\s*(?:\?\?\s*null\s*)?\]$",
        RegexOptions.CultureInvariant);
    static readonly Regex TableArgumentWrapper = new Regex(
        @"^(?:\$\{\s*[A-Za-z_$][\w$]*\s*\}\s*)?EVALUATE\s+CALCULATETABLE\s*\(\s*\$\{\s*(?<parameter>[A-Za-z_$][\w$]*)\s*\}\s*[,)]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex RowExpression = new Regex(@"^\s*ROW\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SelectColumnsInput = new Regex(@"\bEVALUATE\s+SELECTCOLUMNS\s*\(\s*[A-Za-z_][\w]*\s*,\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex DaxCompositionTokens = new Regex(@"//[^\r\n]*|--[^\r\n]*|/\*[\s\S]*?\*/|""(?:[^""]|"""")*""|'(?:[^']|'')*'|\[(?:[^\]]|\]\])*\]|[^\s]", RegexOptions.CultureInvariant);
    static readonly Regex TablePlaceholder = new Regex(@"\A__[A-Za-z0-9_]+__\z", RegexOptions.CultureInvariant);
    static readonly Regex LiteralTableName = new Regex(@"\A[\w .&()|,-]+\z", RegexOptions.CultureInvariant);

    // A quoted string or a backtick string with no interpolation; bundlers emit either for the same constant.
    bool IsStringValue(int index)
    {
        return index >= 0 && index < tokens.Count && (tokens[index].Kind == "string" || (tokens[index].Kind == "template" && !tokens[index].Value.Contains("${")));
    }

    bool IsPlainJsLiteral(int index)
    {
        return (K(index) == "string" || K(index) == "template") && !V(index).Contains("${");
    }

    bool IsLiteralReplacementQuery(int index)
    {
        return CIs(index - 1, ":") && CIn(index - 2, "query", "dax") && K(index - 3) == "punct" && In(index - 3, "{", ",") &&
            CIs(index + 1, ".") && CIs(index + 2, "replaceAll") && CIs(index + 3, "(") &&
            IsPlainJsLiteral(index + 4) && CIs(index + 5, ",") && IsPlainJsLiteral(index + 6) &&
            CIs(index + 7, ")") && K(index + 8) == "punct" && In(index + 8, ",", "}") &&
            TablePlaceholder.IsMatch(V(index + 4)) && LiteralTableName.IsMatch(V(index + 6)) &&
            V(index + 6).Trim().Length > 0 && !TablePlaceholder.IsMatch(V(index + 6));
    }

    void FindLiteralTableReplacements()
    {
        if (literalReplacementSites.Count == 0) return;
        Dictionary<int, FaQuery> queriesByStart = ordered.Where(q => q.Evidence == "StaticCandidate").ToDictionary(q => q.Start);
        foreach (List<int> sites in literalReplacementSites.Values)
        {
            // A second use outside a supported replacement can be a shadowing declaration or a different query consumer.
            if (sites.Count < 2) continue;
            int declaration = sites[0];
            int block;
            FaQuery query;
            if (!compositionDeclarations.TryGetValue(declaration, out block) || block != -1 ||
                !IsPlainJsLiteral(declaration + 2) || K(declaration + 3) != "punct" || !In(declaration + 3, ",", ";") ||
                !queriesByStart.TryGetValue(tokens[declaration + 2].Start, out query) ||
                sites.Skip(1).Any(site => !IsLiteralReplacementQuery(site))) continue;
            foreach (int site in sites.Skip(1))
            {
                string placeholder = "'" + V(site + 4) + "'";
                string table = "'" + V(site + 6) + "'";
                List<string> references = new List<string>();
                for (Match token = DaxCompositionTokens.Match(query.Text); token.Success; token = token.NextMatch())
                {
                    if (token.Value != placeholder) continue;
                    Match field = token.NextMatch();
                    if (field.Success && field.Value.StartsWith("[", StringComparison.Ordinal) && field.Value.EndsWith("]", StringComparison.Ordinal))
                    {
                        references.Add(table + field.Value);
                    }
                }
                AddComposedFieldRow(query, references.Distinct(StringComparer.Ordinal).ToList());
            }
        }
    }

    static void AddComposedFieldRow(FaQuery query, List<string> references)
    {
        if (references.Count == 0) return;
        string row = "ROW(" + string.Join(", ", references.Select((reference, index) => "\"Field" + index + "\", " + reference)) + ")";
        if (!query.ComposedRows.Contains(row)) query.ComposedRows.Add(row);
    }

    static bool IsLiteralRow(string text)
    {
        Match head = RowExpression.Match(text);
        if (!head.Success || text.Contains("${")) return false;
        int depth = 0;
        for (Match token = DaxCompositionTokens.Match(text, head.Length - 1); token.Success; token = token.NextMatch())
        {
            if (token.Value == "(") depth++;
            else if (token.Value == ")" && --depth == 0) return string.IsNullOrWhiteSpace(text.Substring(token.Index + 1));
        }
        return false;
    }

    void FindComposedRows()
    {
        List<FaQuery> dynamicQueries = ordered.Where(q => q.Evidence == "DynamicTemplate").ToList();
        if (dynamicQueries.Count == 0) return;
        var projectionQueries = dynamicQueries.SelectMany(q => q.Expressions.Select(e => new { Query = q, Expression = e, Match = ColumnProjection.Match(e) }))
            .Where(item => item.Match.Success);
        foreach (var item in projectionQueries)
        {
            string marker = "${" + item.Expression + "}";
            int position = item.Query.Text.IndexOf(marker, StringComparison.Ordinal);
            if (position < 0 || item.Query.Text.IndexOf(marker, position + marker.Length, StringComparison.Ordinal) >= 0) continue;
            string suffix = item.Query.Text.Substring(position + marker.Length).TrimStart();
            if (!suffix.StartsWith(",", StringComparison.Ordinal) && !suffix.StartsWith(")", StringComparison.Ordinal)) continue;
            string prefix = item.Query.Text.Substring(0, position);
            Match projection = SelectColumnsInput.Match(prefix);
            if (!projection.Success) continue;
            // A textual match inside a DAX string or comment is not a projection.
            if (DaxCompositionTokens.Matches(item.Query.Text).Cast<Match>().TakeWhile(m => m.Index < projection.Index)
                .Any(m => m.Index + m.Length > projection.Index)) continue;
            string table = item.Match.Groups["table"].Value;
            List<string> fields = ReadProjectionFields(item.Match.Groups["list"].Value, item.Query.Start);
            AddComposedFieldRow(item.Query, fields.Select(f => "'" + table + "'[" + f + "]").ToList());
        }

        Dictionary<int, FaQuery> wrappers = dynamicQueries.Where(q => TableArgumentWrapper.IsMatch(q.Text)).ToDictionary(q => q.Start);
        if (wrappers.Count == 0) return;
        foreach (KeyValuePair<int, int> declaration in compositionDeclarations)
        {
            int site = declaration.Key;
            if (K(site + 2) != "word" || !Is(site + 3, "=>")) continue;
            int literal = FindInlineLiteral(site + 3);
            FaQuery query;
            if (literal < 0 || K(literal) != "template" || !wrappers.TryGetValue(tokens[literal].Start, out query) ||
                TableArgumentWrapper.Match(query.Text).Groups["parameter"].Value != V(site + 2) ||
                K(literal + 1) != "punct" || !In(literal + 1, ",", ";", "}")) continue;
            FaRange scope = FunctionAt(tokens[site].Start);
            if (scope == null || scope.OpenIndex != declaration.Value) continue;
            List<string> rows = new List<string>();
            bool safe = true;
            for (int i = scope.OpenIndex + 1; i < scope.CloseIndex; i++)
            {
                if (i == site || K(i) != "word" || !CIs(i, V(site))) continue;
                int argument = i + 2;
                if (!Is(i + 1, "(") || In(i - 1, ".", "?", "new") ||
                    (K(argument) != "string" && K(argument) != "template") || !Is(argument + 1, ")"))
                {
                    safe = false;
                    break;
                }
                if (CIs(i - 1, "return") && !src.Substring(tokens[i - 1].End, tokens[i].Start - tokens[i - 1].End).Any(c => c == '\r' || c == '\n' || c == '\u2028' || c == '\u2029') &&
                    (In(argument + 2, ";", "}") || CIn(argument + 2, "case", "default")) &&
                    IsLiteralRow(V(argument)))
                {
                    rows.Add(V(argument));
                }
            }
            if (safe) query.ComposedRows.AddRange(rows.Distinct(StringComparer.Ordinal));
        }
    }

    // Literal `Table[Column]` strings that name a column of the table a query returns in full are result-column
    // lookups; the query returns every column of that table, so each one is part of its result.
    void FindWholeTableResultColumns()
    {
        foreach (FaQuery query in ordered)
        {
            if (!string.Equals(query.Evidence, "StaticCandidate", StringComparison.Ordinal)) continue;
            Match whole = WholeTableQuery.Match(query.Text);
            if (!whole.Success) continue;
            string table = whole.Groups["table"].Value;
            string quoted = "'" + table + "'[";
            string plain = table + "[";
            List<string> references = new List<string>();
            foreach (FaTok token in tokens)
            {
                if ((token.Kind != "string" && token.Kind != "template") || token.Value.IndexOf("${", StringComparison.Ordinal) >= 0 ||
                    !token.Value.EndsWith("]", StringComparison.Ordinal)) continue;
                string prefix = token.Value.StartsWith(quoted, StringComparison.Ordinal) ? quoted :
                    token.Value.StartsWith(plain, StringComparison.Ordinal) ? plain : null;
                if (prefix == null) continue;
                string field = token.Value.Substring(prefix.Length, token.Value.Length - prefix.Length - 1);
                if (FieldName.IsMatch(field)) references.Add(quoted + field + "]");
            }
            AddComposedFieldRow(query, references.Distinct(StringComparer.Ordinal).ToList());
        }
    }

    Dictionary<string, List<FaNameDecl>> nameDeclarations;

    void BuildNameDeclarations()
    {
        nameDeclarations = new Dictionary<string, List<FaNameDecl>>(StringComparer.Ordinal);
        Stack<int> blocks = new Stack<int>();
        for (int i = 0; i < tokens.Count; i++)
        {
            FaTok token = tokens[i];
            if (token.Kind == "punct")
            {
                if (token.Value == "{") blocks.Push(i);
                else if (token.Value == "}" && blocks.Count > 0) blocks.Pop();
                continue;
            }
            if (token.Kind != "word") continue;
            string keyword = null;
            int anchor = token.Start;
            if (CIs(i - 1, "function") && Is(i + 1, "(")) { keyword = "function"; anchor = tokens[i - 1].Start; }
            else if (CIn(i - 1, "const", "let", "var") && Is(i + 1, "=")) { keyword = tokens[i - 1].Value; anchor = tokens[i - 1].Start; }
            else if (inlineDeclarators.Contains(i)) keyword = "var";
            if (keyword == null) continue;
            FaNameDecl declaration = new FaNameDecl { Index = i, Keyword = keyword, ScopeStart = 0, ScopeEnd = src.Length };
            int close;
            if (blocks.Count > 0 && punctCloseByOpen.TryGetValue(blocks.Peek(), out close))
            {
                declaration.ScopeStart = tokens[blocks.Peek()].Start;
                declaration.ScopeEnd = tokens[close].End;
            }
            List<FaNameDecl> list;
            if (!nameDeclarations.TryGetValue(token.Value, out list)) { list = new List<FaNameDecl>(); nameDeclarations[token.Value] = list; }
            list.Add(declaration);
        }
    }

    // The one declaration that governs a name at a position, or null when two could (a minified bundle reuses names).
    FaNameDecl ResolveName(string name, int position)
    {
        if (nameDeclarations == null) BuildNameDeclarations();
        List<FaNameDecl> list;
        if (!nameDeclarations.TryGetValue(name, out list)) return null;
        FaNameDecl best = null;
        bool tie = false;
        foreach (FaNameDecl declaration in list)
        {
            if (position < declaration.ScopeStart || position > declaration.ScopeEnd) continue;
            int size = declaration.ScopeEnd - declaration.ScopeStart;
            if (best == null || size < best.ScopeEnd - best.ScopeStart) { best = declaration; tie = false; }
            else if (size == best.ScopeEnd - best.ScopeStart) tie = true;
        }
        if (best == null || tie) return null;
        int bestSize = best.ScopeEnd - best.ScopeStart;
        foreach (FaRange range in functionRanges)
        {
            if (range.Start <= position && position <= range.End && range.End - range.Start < bestSize &&
                range.Parameters != null && Array.IndexOf(range.Parameters, name) >= 0) return null;
        }
        return best;
    }

    bool IsReassigned(string name, int declarationIndex)
    {
        for (int i = 1; i < tokens.Count - 1; i++)
        {
            if (i == declarationIndex || K(i) != "word" || !CIs(i, name) || !Is(i + 1, "=") || inlineDeclarators.Contains(i)) continue;
            if (CIn(i - 1, "const", "let", "var", "function", ".") || K(i - 1) == "word") continue;
            return true;
        }
        return false;
    }

    string SourceSpan(int start, int end)
    {
        int from = int.MaxValue, to = 0;
        for (int i = start; i < end; i++)
        {
            from = Math.Min(from, tokens[i].Start);
            to = Math.Max(to, tokens[i].End);
        }
        return from < to ? src.Substring(from, to - from) : "";
    }

    // Token range [start, end) of the only expression a function returns, or false when it can return from several places.
    bool TryGetReturnExpression(int nameIndex, out int start, out int end, out string[] parameters)
    {
        start = -1;
        end = -1;
        parameters = null;
        int bodyIndex;
        if (CIs(nameIndex - 1, "function") && Is(nameIndex + 1, "("))
        {
            FaInlineParameters parsed = GetInlineParameters(nameIndex + 1);
            if (parsed == null) return false;
            parameters = parsed.Parameters;
            bodyIndex = parsed.Close + 1;
        }
        else if (Is(nameIndex + 1, "=") && Is(nameIndex + 2, "("))
        {
            FaInlineParameters parsed = GetInlineParameters(nameIndex + 2);
            if (parsed == null || !Is(parsed.Close + 1, "=>")) return false;
            parameters = parsed.Parameters;
            bodyIndex = parsed.Close + 2;
        }
        else if (Is(nameIndex + 1, "=") && K(nameIndex + 2) == "word" && Is(nameIndex + 3, "=>"))
        {
            parameters = new string[] { V(nameIndex + 2) };
            bodyIndex = nameIndex + 4;
        }
        else return false;
        if (bodyIndex >= tokens.Count) return false;
        if (!Is(bodyIndex, "{"))
        {
            start = bodyIndex;
            end = ExpressionBodyEnd(bodyIndex) + 1;
            return end > start && end <= tokens.Count;
        }
        int close = FindClose(bodyIndex);
        if (close < 0) return false;
        int returnIndex = -1;
        for (int i = bodyIndex + 1; i < close; i++)
        {
            if (K(i) != "word" || !CIs(i, "return")) continue;
            if (returnIndex >= 0) return false;
            returnIndex = i;
        }
        if (returnIndex < 0) return false;
        int level = 0;
        int cursor = returnIndex + 1;
        while (cursor < close)
        {
            if (K(cursor) == "punct")
            {
                if (In(cursor, "(", "[", "{")) level++;
                else if (In(cursor, ")", "]", "}")) level--;
                else if (Is(cursor, ";") && level == 0) break;
            }
            cursor++;
        }
        start = returnIndex + 1;
        end = cursor;
        return end > start;
    }

    // Functions that hand back their first parameter after replacing literal placeholders, like `e=>e.replace("/*X*/", y)`.
    // The search starts at the few `.replace("literal", ...)` calls and works outward to the function that owns the receiver.
    List<FaFillWrapper> FindFillWrappers()
    {
        List<FaFillWrapper> found = new List<FaFillWrapper>();
        HashSet<int> tried = new HashSet<int>();
        for (int i = 3; i < tokens.Count - 3; i++)
        {
            if (K(i) != "word" || !(CIs(i, "replace") || CIs(i, "replaceAll")) || !Is(i - 1, ".") || K(i - 2) != "word" || !Is(i + 1, "(")) continue;
            int literal = FindInlineLiteral(i + 1);
            if (literal < 0 || V(literal).IndexOf("${", StringComparison.Ordinal) >= 0) continue;
            string receiver = V(i - 2);
            int nameIndex = -1;
            FaRange owner = FunctionAt(tokens[i].Start);
            if (owner != null && owner.Parameters != null && owner.Parameters.Length > 0 && owner.Parameters[0] == receiver)
            {
                if (CIs(owner.ParameterOpen - 2, "function")) nameIndex = owner.ParameterOpen - 1;
                else if (Is(owner.ParameterOpen - 1, "=")) nameIndex = owner.ParameterOpen - 2;
            }
            if (nameIndex < 0 && Is(i - 3, "=>"))
            {
                if (K(i - 4) == "word" && CIs(i - 4, receiver) && Is(i - 5, "=")) nameIndex = i - 6;
                else if (Is(i - 4, ")") && CIs(i - 5, receiver) && Is(i - 6, "(") && Is(i - 7, "=")) nameIndex = i - 8;
            }
            if (nameIndex < 0 || K(nameIndex) != "word" || !tried.Add(nameIndex)) continue;
            int start, end;
            string[] parameters;
            if (!TryGetReturnExpression(nameIndex, out start, out end, out parameters) || parameters.Length == 0 || parameters[0].Length == 0) continue;
            List<string[]> chain = FaTemplateExpander.ReplaceChain(SourceSpan(start, end), parameters[0]);
            if (chain == null) continue;
            found.Add(new FaFillWrapper { Name = V(nameIndex), NameIndex = nameIndex, ExpressionPosition = tokens[start].Start, Fills = chain });
        }
        return found;
    }

    // The query template that a constant holds, when the name is declared once for it and never reassigned.
    FaQuery ResolveQueryConstant(string name, int position, Dictionary<int, FaQuery> queriesByStart)
    {
        FaNameDecl declaration = ResolveName(name, position);
        if (declaration == null || !FaPs.CIn(declaration.Keyword, "const", "let", "var") || !Is(declaration.Index + 1, "=") ||
            IsReassigned(name, declaration.Index)) return null;
        int literal = FindInlineLiteral(declaration.Index + 1);
        FaQuery query;
        if (literal < 0 || !TestInlineLiteralEnd(literal + 1) || !queriesByStart.TryGetValue(tokens[literal].Start, out query)) return null;
        return query;
    }

    // A query handed to a function that fills its literal placeholders gains the references the fill always contains.
    void FindFilledPlaceholders()
    {
        Dictionary<int, FaQuery> queriesByStart = new Dictionary<int, FaQuery>();
        foreach (FaQuery query in ordered)
        {
            if (string.Equals(query.Evidence, "StaticCandidate", StringComparison.Ordinal) && !queriesByStart.ContainsKey(query.Start)) queriesByStart.Add(query.Start, query);
        }
        if (queriesByStart.Count == 0) return;
        Dictionary<string, List<FaFillWrapper>> wrappers = new Dictionary<string, List<FaFillWrapper>>(StringComparer.Ordinal);
        foreach (FaFillWrapper wrapper in FindFillWrappers())
        {
            List<FaFillWrapper> list;
            if (!wrappers.TryGetValue(wrapper.Name, out list)) { list = new List<FaFillWrapper>(); wrappers[wrapper.Name] = list; }
            list.Add(wrapper);
        }
        if (wrappers.Count == 0) return;
        for (int i = 1; i < tokens.Count - 3; i++)
        {
            List<FaFillWrapper> candidates;
            if (K(i) != "word" || !Is(i + 1, "(") || CIn(i - 1, ".", "function", "new") || !wrappers.TryGetValue(V(i), out candidates)) continue;
            FaNameDecl target = ResolveName(V(i), tokens[i].Start);
            FaFillWrapper wrapper = target == null ? null : candidates.FirstOrDefault(w => w.NameIndex == target.Index);
            int argument = i + 2;
            if (wrapper == null || K(argument) != "word" || !In(argument + 1, ",", ")")) continue;
            FaQuery query = ResolveQueryConstant(V(argument), tokens[argument].Start, queriesByStart);
            if (query == null) continue;
            foreach (string[] fill in wrapper.Fills)
            {
                if (query.Text.IndexOf(fill[0], StringComparison.Ordinal) < 0) continue;
                AddComposedFieldRow(query, FilledReferences(fill[1], wrapper.ExpressionPosition));
            }
        }
    }

    List<string> FilledReferences(string expression, int position)
    {
        List<string> references = new List<string>();
        string text = expression.Trim();
        Match trimmed = Regex.Match(text, @"^([A-Za-z_$][\w$]*)\.trim\(\)$", RegexOptions.CultureInvariant);
        Match call = HelperCall.Match(text);
        if (text.Length >= 2 && text[0] == '`' && text[text.Length - 1] == '`')
        {
            CollectFilledReferences(TrimmedName.Replace(text.Substring(1, text.Length - 2), name => "${" + name.Groups[1].Value + "}"), position, references);
        }
        else if (SingleName.IsMatch(text)) CollectFilledReferences("${" + text + "}", position, references);
        else if (trimmed.Success) CollectFilledReferences("${" + trimmed.Groups[1].Value + "}", position, references);
        else if (call.Success && IsSingleCall(text))
        {
            FaNameDecl declaration = ResolveName(call.Groups["name"].Value, position);
            int start, end;
            string[] parameters;
            if (declaration == null || !TryGetReturnExpression(declaration.Index, out start, out end, out parameters)) return references;
            if (Is(start, "["))
            {
                int close = FindClose(start);
                if (close < 0 || close >= end) return references;
                int cursor = start;
                while (cursor < close)
                {
                    int comma = cursor + 1;
                    while (comma < close && !(K(comma) == "punct" && Is(comma, ",")))
                    {
                        if (K(comma) == "punct" && In(comma, "(", "[", "{"))
                        {
                            int nested = FindClose(comma);
                            if (nested < 0) return references;
                            comma = nested + 1;
                        }
                        else comma++;
                    }
                    int literal = FindInlineLiteral(cursor);
                    if (literal >= 0 && literal == comma - 1 && literal < close) CollectFilledReferences(V(literal), tokens[literal].Start, references);
                    cursor = comma;
                }
            }
            else
            {
                int literal = FindInlineLiteral(start - 1);
                if (literal >= 0 && literal == end - 1) CollectFilledReferences(V(literal), tokens[literal].Start, references);
            }
        }
        return references.Distinct(StringComparer.Ordinal).ToList();
    }

    // Expands what can be known statically, drops every interpolation that remains (it may be conditional), and keeps
    // the quoted-table field references of the DAX that is left.
    // The shared expander only reads quote-delimited literal arguments, and bundles often pass simple template strings.
    static string QuoteLiteralArguments(string text)
    {
        return QuotedTemplateArgument.Replace(text, "(\"$1\")");
    }

    void CollectFilledReferences(string text, int position, List<string> references)
    {
        FaTemplateResult expanded = FaTemplateExpander.Expand(QuoteLiteralArguments(text), position, inlineBindings);
        string resolved = expanded.Failed ? text : expanded.Text;
        resolved = Regex.Replace(resolved, @"\$\{\s*([A-Za-z_$][\w$]*)\s*\}", delegate(Match name) { return ExpandHelperConstant(name.Groups[1].Value, position) ?? name.Value; });
        string stripped = FaTemplateExpander.StripInterpolations(resolved);
        if (stripped == null) return;
        List<string> pieces = DaxCompositionTokens.Matches(stripped).Cast<Match>().Select(m => m.Value).ToList();
        for (int i = 0; i + 1 < pieces.Count; i++)
        {
            string table = pieces[i];
            string field = pieces[i + 1];
            if (table.Length < 3 || table[0] != '\'' || table[table.Length - 1] != '\'' || table.IndexOf('\u0001') >= 0 ||
                field.Length < 3 || field[0] != '[' || field[field.Length - 1] != ']' || field.IndexOf('\u0001') >= 0 ||
                !FieldName.IsMatch(field.Substring(1, field.Length - 2))) continue;
            references.Add(table + field);
        }
    }

    // `const Op = Dp("Original Support Channel")`: a constant that is one helper call with a literal argument.
    string ExpandHelperConstant(string name, int position)
    {
        FaNameDecl declaration = ResolveName(name, position);
        if (declaration == null || !FaPs.CIn(declaration.Keyword, "const", "let", "var") || !Is(declaration.Index + 1, "=") ||
            K(declaration.Index + 2) != "word" || !Is(declaration.Index + 3, "(") || IsReassigned(name, declaration.Index)) return null;
        int close = FindClose(declaration.Index + 3);
        if (close < 0 || !In(close + 1, ",", ";", "}")) return null;
        Match helper = HelperConstant.Match(SourceSpan(declaration.Index + 2, close + 1));
        if (!helper.Success) return null;
        FaTemplateResult expanded = FaTemplateExpander.Expand("${" + QuoteLiteralArguments(helper.Value) + "}", tokens[declaration.Index].Start, inlineBindings);
        return expanded.Failed || expanded.Text.IndexOf("${", StringComparison.Ordinal) >= 0 ? null : expanded.Text;
    }

    List<string> ReadProjectionFields(string name, int position)
    {
        List<string> empty = new List<string>();
        int site = -1;
        // Every use must be a recognized read. A second declaration, mutation or escape invalidates the proof.
        for (int i = 0; i < tokens.Count; i++)
        {
            if (K(i) != "word" || !CIs(i, name)) continue;
            int block;
            if (compositionDeclarations.TryGetValue(i, out block) && Is(i + 2, "["))
            {
                if (site >= 0 || block >= 0 || tokens[i].Start >= position) return empty;
                site = i;
            }
            else
            {
                int close = FindClose(i + 3);
                if (!Is(i + 1, ".") || !CIs(i + 2, "map") || !Is(i + 3, "(") || close < 0) return empty;
                int joinEnd = Is(close + 1, ".") && CIs(close + 2, "join") && Is(close + 3, "(") ? FindClose(close + 3) : -1;
                if (!(joinEnd >= 0 && ColumnProjection.IsMatch(src.Substring(tokens[i].Start, tokens[joinEnd].End - tokens[i].Start))) &&
                    !ReadOnlyLabelMap.IsMatch(src.Substring(tokens[i + 3].End, tokens[close].Start - tokens[i + 3].End).Trim())) return empty;
            }
        }
        if (site < 0) return empty;
        int end = FindClose(site + 2);
        if (end < 0 || !In(end + 1, ",", ";", "}")) return empty;
        List<string> fields = new List<string>();
        int cursor = site + 3;
        while (Is(cursor, "{"))
        {
            cursor++;
            string field = null;
            HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);
            while ((K(cursor) == "word" || K(cursor) == "string") && Is(cursor + 1, ":") && K(cursor + 2) == "string")
            {
                string key = V(cursor);
                if (!keys.Add(key)) return empty;
                if (key == "field") field = V(cursor + 2);
                cursor += 3;
                if (!Is(cursor, ",")) break;
                cursor++;
            }
            if (!Is(cursor, "}") || !keys.Contains("label") || string.IsNullOrEmpty(field) || field.IndexOfAny(new[] { '[', ']', '\r', '\n' }) >= 0) return empty;
            fields.Add(field);
            cursor++;
            if (!Is(cursor, ",")) break;
            cursor++;
        }
        return cursor == end ? fields : empty;
    }

    List<int> aliasSites = new List<int>();
    Dictionary<string, List<FaDecl>> declarationsByName = new Dictionary<string, List<FaDecl>>(StringComparer.Ordinal);

    // `const yBe=ej` makes yBe another name for a binding that is already registered.
    void ResolveBindingAliases()
    {
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (int aliasIndex in aliasSites)
            {
                string aliasName = tokens[aliasIndex].Value;
                FaBinding existingAlias;
                bool registered = false;
                if (inlineBindings.TryGetValue(aliasName, out existingAlias))
                {
                    for (FaBinding scan = existingAlias; scan != null; scan = scan.Next) { if (scan.NameIndex == aliasIndex) registered = true; }
                }
                if (registered) continue;
                int open = inlineEnclosingOpen[aliasIndex];
                int close = -1;
                if (open >= 0 && !punctCloseByOpen.TryGetValue(open, out close)) continue;
                FaBinding source = null;
                int sourceIndex = aliasIndex + 2;
                FaBinding head;
                if (inlineBindings.TryGetValue(tokens[sourceIndex].Value, out head))
                {
                    int probe = tokens[aliasIndex].Start;
                    foreach (string kind in new string[] { "Function", "Constant" })
                    {
                        source = FaTemplateExpander.FindBinding(inlineBindings, tokens[sourceIndex].Value, kind, probe);
                        if (source != null) break;
                    }
                }
                if (source == null) continue;
                FaBinding binding = source.Copy();
                binding.Next = null;
                binding.Excluded = null;
                binding.NameIndex = aliasIndex;
                binding.ScopeStart = open >= 0 ? tokens[open].Start : 0;
                binding.ScopeEnd = open >= 0 ? tokens[close].End : -1;
                FaBinding tail;
                if (inlineBindings.TryGetValue(aliasName, out tail))
                {
                    while (tail.Next != null) tail = tail.Next;
                    tail.Next = binding;
                }
                else inlineBindings[aliasName] = binding;
            }
        }
    }

    // Every place a name is declared: variables and functions (block or function scoped) and function parameters.
    void CollectExclusions()
    {
        List<FaFunctionScope> functionScopes = CollectFunctionScopes(inlineNeeded);
        Dictionary<string, List<FaDecl>> declarations = new Dictionary<string, List<FaDecl>>(StringComparer.Ordinal);
        foreach (int site in inlineSites)
        {
            string keyword;
            if (!declarationKeyword.TryGetValue(site, out keyword)) continue;
            string name = tokens[site].Value;
            int start = 0;
            int end = int.MaxValue;
            if (keyword == "var" || keyword == "function")
            {
                int smallest = int.MaxValue;
                foreach (FaFunctionScope scope in functionScopes)
                {
                    int tokenStart = tokens[site].Start;
                    if (scope.Start <= tokenStart && tokenStart <= scope.End && scope.End - scope.Start < smallest)
                    {
                        smallest = scope.End - scope.Start;
                        start = scope.Start;
                        end = scope.End;
                    }
                }
            }
            else
            {
                int open = inlineEnclosingOpen[site];
                int close;
                if (open >= 0 && punctCloseByOpen.TryGetValue(open, out close)) { start = tokens[open].Start; end = tokens[close].End; }
            }
            AddDeclaration(declarations, name, start, end, site);
        }
        foreach (FaFunctionScope scope in functionScopes)
        {
            foreach (string name in scope.Names) AddDeclaration(declarations, name, scope.Start, scope.End, -1);
        }
        declarationsByName = declarations;
        foreach (KeyValuePair<string, FaBinding> pair in inlineBindings)
        {
            List<FaDecl> others;
            if (!declarations.TryGetValue(pair.Key, out others)) continue;
            for (FaBinding binding = pair.Value; binding != null; binding = binding.Next)
            {
                foreach (FaDecl other in others)
                {
                    if (other.TokenIndex == binding.NameIndex) continue;
                    if (binding.ScopeEnd >= 0 && (other.Start < binding.ScopeStart || other.End > binding.ScopeEnd)) continue;
                    if (binding.Excluded == null) binding.Excluded = new List<int>();
                    binding.Excluded.Add(other.Start);
                    binding.Excluded.Add(other.End);
                }
            }
        }
    }

    static void AddDeclaration(Dictionary<string, List<FaDecl>> declarations, string name, int start, int end, int tokenIndex)
    {
        List<FaDecl> list;
        if (!declarations.TryGetValue(name, out list)) { list = new List<FaDecl>(); declarations[name] = list; }
        list.Add(new FaDecl { Name = name, Start = start, End = end, TokenIndex = tokenIndex });
    }

    // End token index of an arrow function's expression body that starts at token start.
    int ExpressionBodyEnd(int start)
    {
        int level = 0;
        int cursor = start;
        while (cursor < tokens.Count)
        {
            string value = tokens[cursor].Kind == "punct" ? tokens[cursor].Value : null;
            if (value != null)
            {
                if (value == "(" || value == "[" || value == "{") level++;
                else if (value == ")" || value == "]" || value == "}")
                {
                    if (level == 0) break;
                    level--;
                }
                else if ((value == "," || value == ";") && level == 0) break;
            }
            cursor++;
        }
        return cursor - 1;
    }

    // Spans of every function-like construct with the names it binds (all words of its parameter list, which also
    // covers destructuring patterns): function declarations, arrow functions, methods and catch clauses.
    List<FaFunctionScope> CollectFunctionScopes(HashSet<string> keepNames)
    {
        List<FaFunctionScope> scopes = new List<FaFunctionScope>();
        Dictionary<int, int> openByClose = new Dictionary<int, int>();
        foreach (KeyValuePair<int, int> pair in punctCloseByOpen) openByClose[pair.Value] = pair.Key;
        for (int index = 0; index < tokens.Count; index++)
        {
            FaTok token = tokens[index];
            int paramOpen = -1;
            int paramClose = -1;
            int bodyStart = -1;
            int bodyEnd = -1;
            List<string> names = new List<string>();
            if (token.Kind == "word" && token.Value == "function")
            {
                paramOpen = Is(index + 1, "(") ? index + 1 : (K(index + 1) == "word" && Is(index + 2, "(") ? index + 2 : -1);
                if (paramOpen < 0 || !punctCloseByOpen.TryGetValue(paramOpen, out paramClose)) continue;
                int brace = paramClose + 1;
                int braceClose;
                if (!Is(brace, "{") || !punctCloseByOpen.TryGetValue(brace, out braceClose)) continue;
                bodyStart = paramOpen;
                bodyEnd = braceClose;
            }
            else if (token.Kind == "punct" && token.Value == "=>")
            {
                if (Is(index - 1, ")") && openByClose.TryGetValue(index - 1, out paramOpen)) { paramClose = index - 1; bodyStart = paramOpen; }
                else if (K(index - 1) == "word" && !Is(index - 2, ".")) { paramOpen = index - 2; paramClose = index; bodyStart = index - 1; names.Add(tokens[index - 1].Value); }
                else continue;
                int bodyFirst = index + 1;
                int closeBrace;
                if (Is(bodyFirst, "{") && punctCloseByOpen.TryGetValue(bodyFirst, out closeBrace)) bodyEnd = closeBrace;
                else bodyEnd = ExpressionBodyEnd(bodyFirst);
            }
            else if (token.Kind == "word" && Is(index + 1, "(") && !FaPs.CIn(token.Value, "if", "for", "while", "switch", "with", "function", "return", "typeof", "new", "await", "void", "delete", "in", "of", "else", "do", "case", "throw", "yield"))
            {
                paramOpen = index + 1;
                int braceClose;
                if (!punctCloseByOpen.TryGetValue(paramOpen, out paramClose) || !Is(paramClose + 1, "{") || !punctCloseByOpen.TryGetValue(paramClose + 1, out braceClose)) continue;
                bodyStart = paramOpen;
                bodyEnd = braceClose;
            }
            else continue;
            if (names.Count == 0)
            {
                for (int i = paramOpen + 1; i < paramClose; i++)
                {
                    if (tokens[i].Kind == "word" && keepNames.Contains(tokens[i].Value)) names.Add(tokens[i].Value);
                }
            }
            else
            {
                names = names.Where(n => keepNames.Contains(n)).ToList();
            }
            if (bodyEnd < bodyStart || bodyEnd >= tokens.Count) continue;
            FaFunctionScope scope = new FaFunctionScope();
            scope.Start = tokens[bodyStart].Start;
            scope.End = tokens[bodyEnd].End;
            scope.Names = names;
            scopes.Add(scope);
        }
        return scopes;
    }

    void ExpandInlineQueries()
    {
        if (inlineBindings.Count == 0) return;
        foreach (FaQuery query in ordered)
        {
            if (query.Expressions.Count == 0) continue;
            FaTemplateResult result = FaTemplateExpander.Expand(query.Text, query.Start, inlineBindings);
            if (result.Failed || string.Equals(result.Text, query.Text, StringComparison.Ordinal)) continue;
            query.Text = result.Text.Trim();
            query.Expressions = result.Expressions;
            if (query.Expressions.Count == 0 && string.Equals(query.Evidence, "DynamicTemplate", StringComparison.Ordinal)) query.Evidence = "StaticCandidate";
        }
    }

    // Interpolations that only carry data cannot declare VARs, columns or tables, so the dependency stage can treat them
    // as plain values instead of an opaque fragment.
    static readonly Regex MathCall = new Regex(@"^Math\.[A-Za-z]+\(", RegexOptions.CultureInvariant);
    static readonly Regex ReplaceCall = new Regex(@"^[A-Za-z_$][\w$]*\.(?:replace|replaceAll)\(", RegexOptions.CultureInvariant);
    static readonly Regex HelperCall = new Regex(@"^(?<name>[A-Za-z_$][\w$]*)\(", RegexOptions.CultureInvariant);
    HashSet<string> valueHelpers;

    static bool IsSingleCall(string expression)
    {
        int open = expression.IndexOf('(');
        if (open < 0 || expression[expression.Length - 1] != ')') return false;
        int level = 0;
        for (int i = open; i < expression.Length; i++)
        {
            char c = expression[i];
            if (c == '"' || c == '\'' || c == '`')
            {
                i++;
                while (i < expression.Length && expression[i] != c) { if (expression[i] == '\\') i++; i++; }
                continue;
            }
            if (c == '(') level++;
            else if (c == ')')
            {
                level--;
                if (level == 0) return i == expression.Length - 1;
            }
        }
        return false;
    }

    // A return expression that is plain computation (no text) or just escapes its parameter's text.
    bool IsValueReturn(int start, int end, string[] parameters)
    {
        if (start >= end) return false;
        bool arithmetic = false;
        for (int i = start; i < end; i++)
        {
            FaTok token = tokens[i];
            if (token.Kind == "string" || token.Kind == "template" || token.Kind == "regex") { arithmetic = false; break; }
            if (token.Kind == "punct" && FaPs.CIn(token.Value, "*", "+", "-", "/", "%")) arithmetic = true;
            if (token.Kind == "word" && FaPs.CIn(token.Value, "Math", "Date", "Number")) arithmetic = true;
        }
        if (arithmetic) return true;
        return K(start) == "word" && Array.IndexOf(parameters, tokens[start].Value) >= 0 && Is(start + 1, ".") &&
            In(start + 2, "replace", "replaceAll") && Is(start + 3, "(") && end == FindClose(start + 3) + 1;
    }

    int FindClose(int open)
    {
        int close;
        return punctCloseByOpen.TryGetValue(open, out close) ? close : -1;
    }

    bool IsValueBody(int bodyStart, string[] parameters)
    {
        if (bodyStart >= tokens.Count) return false;
        if (!Is(bodyStart, "{")) return IsValueReturn(bodyStart, ExpressionBodyEnd(bodyStart) + 1, parameters);
        int close = FindClose(bodyStart);
        if (close < 0) return false;
        int returns = 0;
        for (int index = bodyStart + 1; index < close; index++)
        {
            if (K(index) != "word" || !CIs(index, "return")) continue;
            int level = 0;
            int end = index + 1;
            while (end < close)
            {
                if (K(end) == "punct")
                {
                    if (In(end, "(", "[", "{")) level++;
                    else if (In(end, ")", "]", "}")) { if (level == 0) break; level--; }
                    else if (Is(end, ";") && level == 0) break;
                }
                end++;
            }
            if (!IsValueReturn(index + 1, end, parameters)) return false;
            returns++;
            index = end - 1;
        }
        return returns > 0;
    }

    HashSet<string> FindValueHelpers()
    {
        HashSet<string> helpers = new HashSet<string>(StringComparer.Ordinal);
        foreach (int site in inlineSites)
        {
            string name = tokens[site].Value;
            if (inlineBindingCounts[name] != 1 || site >= tokens.Count - 3) continue;
            if (CIs(site - 1, "function") && Is(site + 1, "("))
            {
                FaInlineParameters parsed = GetInlineParameters(site + 1);
                if (parsed != null && IsValueBody(parsed.Close + 1, parsed.Parameters)) helpers.Add(name);
            }
            else if ((CIn(site - 1, "const", "let", "var") || inlineDeclarators.Contains(site)) && Is(site + 1, "="))
            {
                int valueIndex = site + 2;
                if (Is(valueIndex, "("))
                {
                    FaInlineParameters parsed = GetInlineParameters(valueIndex);
                    if (parsed != null && Is(parsed.Close + 1, "=>") && IsValueBody(parsed.Close + 2, parsed.Parameters)) helpers.Add(name);
                }
                else if (K(valueIndex) == "word" && Is(valueIndex + 1, "=>") && IsValueBody(valueIndex + 2, new string[] { tokens[valueIndex].Value })) helpers.Add(name);
            }
        }
        return helpers;
    }

    // `{ ${value} }` is a DAX table constructor holding scalar values, which cannot declare variables, columns or tables.
    static bool AlwaysInsideBraces(string expression, string text)
    {
        string marker = "${" + expression + "}";
        int found = 0;
        int cursor = 0;
        int at;
        while ((at = text.IndexOf(marker, cursor, StringComparison.Ordinal)) >= 0)
        {
            int before = at - 1;
            while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
            int after = at + marker.Length;
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            if (before < 0 || text[before] != '{' || after >= text.Length || text[after] != '}') return false;
            found++;
            cursor = at + marker.Length;
        }
        return found > 0;
    }

    bool IsValueExpression(string expression, string text)
    {
        string trimmed = expression.Trim();
        if (trimmed.Length == 0) return false;
        if ((MathCall.IsMatch(trimmed) || ReplaceCall.IsMatch(trimmed)) && IsSingleCall(trimmed)) return true;
        Match helper = HelperCall.Match(trimmed);
        if (helper.Success && IsSingleCall(trimmed))
        {
            if (valueHelpers == null) valueHelpers = FindValueHelpers();
            if (valueHelpers.Contains(helper.Groups["name"].Value)) return true;
        }
        if (trimmed.IndexOf('`') < 0 && AlwaysInsideBraces(expression, text)) return true;
        return false;
    }

    void ClassifyValueExpressions()
    {
        foreach (FaQuery query in ordered)
        {
            List<string> candidates = new List<string>(query.Expressions);
            foreach (string expression in query.Expressions) candidates.AddRange(FaTemplateExpander.NestedInterpolations(expression));
            foreach (string expression in candidates)
            {
                if (query.ValueExpressions.Contains(expression)) continue;
                // Nested interpolations sit in their parent expression's text; top-level ones in the query text.
                bool nested = !query.Expressions.Contains(expression);
                string context = nested ? string.Join("\n", query.Expressions.ToArray()) : query.Text;
                if (IsValueExpression(expression, context)) query.ValueExpressions.Add(expression);
            }
        }
    }

    static string StripValueInterpolations(string expression, List<string> valueExpressions)
    {
        foreach (string value in valueExpressions.OrderByDescending(v => v.Length)) expression = expression.Replace("${" + value + "}", " 0 ");
        return expression;
    }

    List<string> ExpressionNames(string expression)
    {
        List<string> found = new List<string>();
        Match head = ExpressionHead.Match(expression);
        if (head.Success) found.Add(head.Groups[1].Value);
        foreach (Match call in CalledName.Matches(expression)) found.Add(call.Groups[1].Value);
        List<string> result = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in found)
        {
            if (IgnoredNames.Contains(name) || UpperName.IsMatch(name)) continue;
            if (seen.Add(name)) result.Add(name);
        }
        return result;
    }

    string DefinitionSnippet(int tokenIndex)
    {
        int snippetStart = Math.Max(0, tokens[tokenIndex].Start - 10);
        return FaPs.CollapseWhitespace(src.Substring(snippetStart, Math.Min(420, src.Length - snippetStart)));
    }

    string DescribeUnexpanded(string name, Dictionary<string, List<int>> sites, Dictionary<string, int> firstUse, int position)
    {
        FaImport importedFrom = moduleImports.FirstOrDefault(i => string.Equals(i.Local, name, StringComparison.Ordinal));
        // Minified names repeat across scopes, so describe the declaration that governs the query's position.
        FaDecl governing = null;
        List<FaDecl> candidates;
        if (FaOptions.Improved && declarationsByName.TryGetValue(name, out candidates))
        {
            foreach (FaDecl decl in candidates)
            {
                if (decl.Start <= position && position <= decl.End && (governing == null || decl.End - decl.Start < governing.End - governing.Start)) governing = decl;
            }
        }
        if (governing != null && governing.TokenIndex < 0) return "is a parameter of an enclosing function, so its value is only known at runtime";
        if (parameterNames.Contains(name) && !(FaOptions.Improved && inlineBindings.ContainsKey(name))) return "is a function parameter, so its value is only known at runtime";
        bool declared = sites.ContainsKey(name);
        if (governing != null)
        {
            sites = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            sites[name] = new List<int> { governing.TokenIndex };
            declared = true;
        }
        if (importedFrom != null && !declared)
        {
            return "is imported as '" + importedFrom.Name + "' from \"" + importedFrom.From + "\"; it is resolved when that file is captured and its definition is a template or a helper that returns one";
        }
        if (!declared)
        {
            string where = "no other use";
            int first;
            if (firstUse.TryGetValue(name, out first))
            {
                int firstStart = Math.Max(0, tokens[first].Start - 70);
                where = FaPs.CollapseWhitespace(src.Substring(firstStart, Math.Min(230, src.Length - firstStart)));
            }
            return "has no declaration in this script (built-in, imported or defined in another asset); first appears in: " + where;
        }
        List<int> list = sites[name];
        if (list.Count > 1) return "is declared " + list.Count + " times, so it cannot be tied to one definition; first: " + DefinitionSnippet(list[0]);
        if (inlineBindings.ContainsKey(name)) return "is an inlinable template, but this use was out of scope, passed an unsupported argument, or too deeply nested";
        int site = list[0];
        if (CIn(site - 1, "const", "let", "var") && Is(site + 1, "=") && !CIs(site + 2, "function") && !Is(site + 2, "(") &&
            !(K(site + 2) == "word" && Is(site + 3, "=>")))
        {
            string declaration = DefinitionSnippet(site);
            return "is a variable assigned from an expression, so it is a runtime value; declaration: " + declaration.Substring(0, Math.Min(120, declaration.Length));
        }
        return "is declared once but is not a single string/template or a function that only returns one; definition: " + DefinitionSnippet(site);
    }

    // Diagnostics for interpolations that could not be expanded: why each helper was skipped and a snippet of its
    // definition. Reported as UnexpandedSource on the query row.
    void BuildDiagnostics()
    {
        HashSet<string> unexpandedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (FaQuery query in ordered)
        {
            foreach (string expression in query.Expressions)
            {
                if (query.ValueExpressions.Contains(expression)) continue;
                foreach (string name in ExpressionNames(StripValueInterpolations(expression, query.ValueExpressions))) unexpandedNames.Add(name);
            }
        }
        // PowerShell hashtables compare keys case-insensitively, so names differing only in case share an entry.
        Dictionary<string, List<int>> diagnosticSites = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> firstUse = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (unexpandedNames.Count > 0)
        {
            for (int tokenIndex = 0; tokenIndex < tokens.Count; tokenIndex++)
            {
                FaTok token = tokens[tokenIndex];
                if (token.Kind != "word" || !unexpandedNames.Contains(token.Value)) continue;
                if (!firstUse.ContainsKey(token.Value)) firstUse[token.Value] = tokenIndex;
                if (tokenIndex == 0) continue;
                if (inlineDeclarators.Contains(tokenIndex) || CIn(tokenIndex - 1, "const", "let", "var", "function", "class") ||
                    (tokenIndex + 1 < tokens.Count && Is(tokenIndex + 1, "=>")))
                {
                    List<int> list;
                    if (!diagnosticSites.TryGetValue(token.Value, out list)) { list = new List<int>(); diagnosticSites[token.Value] = list; }
                    list.Add(tokenIndex);
                }
            }
        }
        foreach (FaQuery query in ordered)
        {
            List<string> notes = new List<string>();
            HashSet<string> seenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (string expression in query.Expressions)
            {
                if (query.ValueExpressions.Contains(expression)) continue;
                foreach (string name in ExpressionNames(StripValueInterpolations(expression, query.ValueExpressions)))
                {
                    if (notes.Count >= 6 || !seenNames.Add(name)) continue;
                    notes.Add(name + " " + DescribeUnexpanded(name, diagnosticSites, firstUse, query.Start));
                }
            }
            string joined = string.Join(" || ", notes.ToArray());
            if (joined.Length > 3000) joined = joined.Substring(0, 3000) + "...";
            query.UnexpandedSource = joined;
        }
    }

    class FaScopeEvent
    {
        public List<long> Add = new List<long>();
        public List<long> Remove = new List<long>();
    }

    int[] scopeStarts;
    List<FaRange> scopeOwners = new List<FaRange>();
    Dictionary<string, string> functionParents = new Dictionary<string, string>(StringComparer.Ordinal);

    void BuildScopes()
    {
        SortedDictionary<int, FaScopeEvent> scopeEvents = new SortedDictionary<int, FaScopeEvent>();
        Dictionary<long, FaRange> rangesByRank = new Dictionary<long, FaRange>();
        for (int rangeIndex = 0; rangeIndex < functionRanges.Count; rangeIndex++)
        {
            FaRange range = functionRanges[rangeIndex];
            // Preserve the original shortest-range rule, including first-match ties and inclusive ends.
            long rank = (long)(range.End - range.Start) * (functionRanges.Count + 1) + rangeIndex;
            rangesByRank[rank] = range;
            foreach (int position in new int[] { range.Start, range.End + 1 })
            {
                if (!scopeEvents.ContainsKey(position)) scopeEvents[position] = new FaScopeEvent();
            }
            scopeEvents[range.Start].Add.Add(rank);
            scopeEvents[range.End + 1].Remove.Add(rank);
        }
        SortedSet<long> activeRanges = new SortedSet<long>();
        List<int> scopePositions = new List<int>();
        foreach (KeyValuePair<int, FaScopeEvent> scopeEvent in scopeEvents)
        {
            foreach (long rank in scopeEvent.Value.Remove) activeRanges.Remove(rank);
            foreach (long rank in scopeEvent.Value.Add)
            {
                FaRange range = rangesByRank[rank];
                string parent = "-1";
                foreach (long candidateRank in activeRanges)
                {
                    FaRange candidate = rangesByRank[candidateRank];
                    if (candidate.End >= range.End)
                    {
                        parent = candidate.Start.ToString();
                        break;
                    }
                }
                functionParents[range.Start.ToString()] = parent;
            }
            foreach (long rank in scopeEvent.Value.Add) activeRanges.Add(rank);
            scopePositions.Add(scopeEvent.Key);
            scopeOwners.Add(activeRanges.Count > 0 ? rangesByRank[activeRanges.Min] : null);
        }
        scopeStarts = scopePositions.ToArray();
    }

    FaRange FunctionAt(int position)
    {
        int index = Array.BinarySearch(scopeStarts, position);
        if (index < 0) index = (~index) - 1;
        return index >= 0 ? scopeOwners[index] : null;
    }

    class FaAliasEntry
    {
        public string Value;
        public int Start;
        public int End;
        public int TokenIndex;
    }

    // Every declaration of a name that holds a connection alias: the alias declarations themselves and any other
    // declaration (parameter, destructured name, other variable) that would hide them.
    Dictionary<string, List<FaAliasEntry>> aliasEntries = new Dictionary<string, List<FaAliasEntry>>(StringComparer.Ordinal);

    void AddAliasDeclaration(string name, int start, int end, int tokenIndex, string value)
    {
        List<FaAliasEntry> list;
        if (!aliasEntries.TryGetValue(name, out list)) { list = new List<FaAliasEntry>(); aliasEntries[name] = list; }
        list.Add(new FaAliasEntry { Value = value, Start = start, End = end, TokenIndex = tokenIndex });
    }

    // Minified bundles reuse names, so a variable holding a connection alias is only the value declared in the
    // innermost scope that contains the use, and nothing nearer (a parameter, a destructured name) may redeclare it.
    void BuildAliasEntries()
    {
        HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
        for (int tokenIndex = 0; tokenIndex < tokens.Count - 2; tokenIndex++)
        {
            if (K(tokenIndex) == "word" && Is(tokenIndex + 1, "=") && IsStringValue(tokenIndex + 2) && IdentifierValue.IsMatch(V(tokenIndex + 2)) &&
                (CIn(tokenIndex - 1, "const", "let", "var") || CIs(tokenIndex - 1, ","))) names.Add(tokens[tokenIndex].Value);
        }
        if (names.Count == 0) return;
        Stack<int> blocks = new Stack<int>();
        for (int tokenIndex = 0; tokenIndex < tokens.Count; tokenIndex++)
        {
            FaTok token = tokens[tokenIndex];
            if (token.Kind == "punct")
            {
                if (token.Value == "{") blocks.Push(tokenIndex);
                else if (token.Value == "}" && blocks.Count > 0) blocks.Pop();
                continue;
            }
            if (token.Kind != "word") continue;
            int blockStart = 0;
            int blockEnd = int.MaxValue;
            int close;
            if (blocks.Count > 0 && punctCloseByOpen.TryGetValue(blocks.Peek(), out close)) { blockStart = tokens[blocks.Peek()].Start; blockEnd = tokens[close].End; }
            if (names.Contains(token.Value) && (CIn(tokenIndex - 1, "const", "let", "var", "function", "class") || (CIs(tokenIndex - 1, ",") && Is(tokenIndex + 1, "="))))
            {
                string value = (Is(tokenIndex + 1, "=") && IsStringValue(tokenIndex + 2) && IdentifierValue.IsMatch(V(tokenIndex + 2))) ? tokens[tokenIndex + 2].Value : null;
                AddAliasDeclaration(token.Value, blockStart, blockEnd, tokenIndex, value);
            }
            else if (CIn(tokenIndex, "const", "let", "var") && (Is(tokenIndex + 1, "{") || Is(tokenIndex + 1, "[")))
            {
                int patternClose;
                if (!punctCloseByOpen.TryGetValue(tokenIndex + 1, out patternClose)) continue;
                for (int i = tokenIndex + 2; i < patternClose; i++)
                {
                    if (tokens[i].Kind == "word" && names.Contains(tokens[i].Value)) AddAliasDeclaration(tokens[i].Value, blockStart, blockEnd, -1, null);
                }
            }
        }
        foreach (FaFunctionScope scope in CollectFunctionScopes(names))
        {
            foreach (string name in scope.Names) AddAliasDeclaration(name, scope.Start, scope.End, -1, null);
        }
    }

    string ResolveAliasVariable(string name, int position)
    {
        List<FaAliasEntry> list;
        if (!aliasEntries.TryGetValue(name, out list)) return null;
        FaAliasEntry best = null;
        bool conflict = false;
        foreach (FaAliasEntry entry in list)
        {
            if (position < entry.Start || position > entry.End) continue;
            if (best == null || entry.Start > best.Start || (entry.Start == best.Start && entry.End < best.End)) { best = entry; conflict = false; }
            else if (entry.Start == best.Start && entry.End == best.End) conflict = true;
        }
        return best == null || conflict ? null : best.Value;
    }

    string ResolveAlias(int tokenIndex)
    {
        if (tokenIndex < 0 || tokenIndex >= tokens.Count) return null;
        FaTok token = tokens[tokenIndex];
        string alias;
        if (IsStringValue(tokenIndex) && IdentifierValue.IsMatch(token.Value)) return token.Value;
        if (token.Kind == "word" && FaOptions.Improved) return ResolveAliasVariable(token.Value, token.Start);
        if (token.Kind == "word" && aliasVariables.TryGetValue(token.Value, out alias)) return alias;
        return null;
    }

    Dictionary<int, Dictionary<string, List<string>>> dependenciesByFunction = new Dictionary<int, Dictionary<string, List<string>>>();

    Dictionary<string, List<string>> FunctionDependencies(FaRange range)
    {
        if (range == null) return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> cached;
        if (dependenciesByFunction.TryGetValue(range.Start, out cached)) return cached;
        Dictionary<string, List<string>> dependencies = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (int index = range.OpenIndex + 1; index < range.CloseIndex - 2; index++)
        {
            if (!In(index, "const", "let", "var")) continue;
            int cursor = index + 1;
            while (cursor < range.CloseIndex)
            {
                if (K(cursor) != "word" || !Is(cursor + 1, "=")) break;
                string name = tokens[cursor].Value;
                int expressionStart = cursor + 2;
                int roundDepth = 0, squareDepth = 0, curlyDepth = 0;
                int expressionEnd = expressionStart;
                while (expressionEnd < range.CloseIndex)
                {
                    if (Is(expressionEnd, "(")) roundDepth++;
                    else if (Is(expressionEnd, ")")) roundDepth--;
                    else if (Is(expressionEnd, "[")) squareDepth++;
                    else if (Is(expressionEnd, "]")) squareDepth--;
                    else if (Is(expressionEnd, "{")) curlyDepth++;
                    else if (Is(expressionEnd, "}")) curlyDepth--;
                    if (roundDepth == 0 && squareDepth == 0 && curlyDepth == 0 && In(expressionEnd, ",", ";")) break;
                    expressionEnd++;
                }
                FaOrderedSet identifiers = new FaOrderedSet();
                for (int dependencyIndex = expressionStart; dependencyIndex < expressionEnd; dependencyIndex++)
                {
                    if (tokens[dependencyIndex].Kind == "word") identifiers.Add(tokens[dependencyIndex].Value);
                }
                dependencies[name] = identifiers.Items;
                if (expressionEnd >= range.CloseIndex || Is(expressionEnd, ";"))
                {
                    index = expressionEnd;
                    break;
                }
                cursor = expressionEnd + 1;
            }
        }
        dependenciesByFunction[range.Start] = dependencies;
        return dependencies;
    }

    Dictionary<string, List<FaQuery>> queryOwners = new Dictionary<string, List<FaQuery>>(StringComparer.OrdinalIgnoreCase);
    Dictionary<int, string> queryOwnerByStart = new Dictionary<int, string>();
    Dictionary<int, FaOrderedSet> queryAliases = new Dictionary<int, FaOrderedSet>();

    void BuildOwners()
    {
        Regex declarationPattern = new Regex(@"(?:(?:const|let|var)\s+|,)\s*(?<name>[a-zA-Z_$][\w$]*)\s*=\s*$", RegexOptions.CultureInvariant);
        Regex functionPattern = new Regex(@"function\s+(?<name>[a-zA-Z_$][\w$]*)\s*\(", RegexOptions.CultureInvariant);
        foreach (FaQuery query in ordered)
        {
            FaRange ownerFunction = FunctionAt(query.Start);
            string owner = ownerFunction != null ? ownerFunction.Name : query.Symbol;
            if (ownerFunction == null)
            {
                int literalIndex;
                if (literalTokenByStart.TryGetValue(query.Start, out literalIndex))
                {
                    if (Is(literalIndex - 1, "=") && K(literalIndex - 2) == "word") owner = tokens[literalIndex - 2].Value;
                }
                if (owner.StartsWith("query_", StringComparison.OrdinalIgnoreCase))
                {
                    int declarationStart = Math.Max(0, query.Start - 500);
                    string declarationPrefix = src.Substring(declarationStart, query.Start - declarationStart);
                    Match declarationMatch = declarationPattern.Match(declarationPrefix);
                    if (declarationMatch.Success) owner = declarationMatch.Groups["name"].Value;
                }
                if (owner.StartsWith("query_", StringComparison.OrdinalIgnoreCase))
                {
                    int prefixStart = Math.Max(0, query.Start - 20000);
                    string prefix = src.Substring(prefixStart, query.Start - prefixStart);
                    MatchCollection functionMatches = functionPattern.Matches(prefix);
                    if (functionMatches.Count > 0) owner = functionMatches[functionMatches.Count - 1].Groups["name"].Value;
                }
            }
            List<FaQuery> owned;
            if (!queryOwners.TryGetValue(owner, out owned)) { owned = new List<FaQuery>(); queryOwners[owner] = owned; }
            owned.Add(query);
            queryOwnerByStart[query.Start] = owner;
            queryAliases[query.Start] = new FaOrderedSet();
        }
    }

    void AddExpressionRoute(string alias, int startIndex, int endIndex, FaRange range)
    {
        if (string.IsNullOrEmpty(alias) || startIndex >= endIndex) return;
        Dictionary<string, List<string>> dependencies = FunctionDependencies(range);
        Stack<string> pendingSymbols = new Stack<string>();
        HashSet<string> seenSymbols = new HashSet<string>(StringComparer.Ordinal);
        for (int index = startIndex; index < endIndex; index++)
        {
            if (tokens[index].Kind == "word") pendingSymbols.Push(tokens[index].Value);
            FaQuery[] contained;
            if (queriesByToken.TryGetValue(index, out contained))
            {
                foreach (FaQuery query in contained) queryAliases[query.Start].Add(alias);
            }
        }
        while (pendingSymbols.Count > 0)
        {
            string symbol = pendingSymbols.Pop();
            if (!seenSymbols.Add(symbol)) continue;
            List<FaQuery> owned;
            if (queryOwners.TryGetValue(symbol, out owned))
            {
                foreach (FaQuery query in owned) queryAliases[query.Start].Add(alias);
            }
            List<string> symbolDependencies;
            if (dependencies.TryGetValue(symbol, out symbolDependencies))
            {
                foreach (string dependency in symbolDependencies) pendingSymbols.Push(dependency);
            }
        }
    }

    // Traces `connection:`/`model:` properties and `semanticModel(alias).query(...)` calls, including routes that
    // pass the alias or the query through wrapper-function parameters.
    void AddWrapperRoutes()
    {
        Dictionary<string, Dictionary<int, string>> wrapperParameterRoutes = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<FaModelRoute>> parameterizedModelRoutes = new Dictionary<string, List<FaModelRoute>>(StringComparer.OrdinalIgnoreCase);
        int[] legacyRoutePositions = legacyRouteSites.ToArray();
        foreach (FaRange range in functionRanges)
        {
            int site = Array.BinarySearch(legacyRoutePositions, range.OpenIndex + 1);
            if (site < 0) site = ~site;
            for (; site < legacyRoutePositions.Length; site++)
            {
                int index = legacyRoutePositions[site];
                if (index >= range.CloseIndex - 5) break;
                string alias = null;
                int aliasParameterIndex = -1;
                int queryStart = -1;
                int queryEnd;
                if (In(index, "connection", "model") && Is(index + 1, ":"))
                {
                    string routeProperty = tokens[index].Value;
                    alias = ResolveAlias(index + 2);
                    if (alias == null && FaPs.Eq(routeProperty, "model") && K(index + 2) == "word")
                    {
                        aliasParameterIndex = Array.IndexOf(range.Parameters, tokens[index + 2].Value);
                    }
                    string queryProperty = FaPs.Eq(routeProperty, "model") ? "dax" : "query";
                    for (int propertyIndex = index + 3; propertyIndex < Math.Min(range.CloseIndex, index + 40); propertyIndex++)
                    {
                        if (Is(propertyIndex, queryProperty) && Is(propertyIndex + 1, ":"))
                        {
                            queryStart = propertyIndex + 2;
                            break;
                        }
                    }
                }
                else if (Is(index, "semanticModel") && Is(index + 1, "("))
                {
                    alias = ResolveAlias(index + 2);
                    bool queryCall = Is(index + 3, ")") && Is(index + 4, ".") && Is(index + 5, "query") && Is(index + 6, "(");
                    if (alias != null && queryCall) queryStart = index + 7;
                    else if (FaOptions.Improved && alias == null && K(index + 2) == "word")
                    {
                        aliasParameterIndex = Array.IndexOf(range.Parameters, tokens[index + 2].Value);
                        if (aliasParameterIndex >= 0)
                        {
                            if (queryCall) queryStart = index + 7;
                            else
                            {
                                // `const client = semanticModel(model); ... client.query(text)` inside the same helper.
                                for (int scan = index + 3; scan < range.CloseIndex - 2; scan++)
                                {
                                    if (Is(scan, "query") && Is(scan - 1, ".") && Is(scan + 1, "(") && K(scan + 2) == "word" &&
                                        Array.IndexOf(range.Parameters, tokens[scan + 2].Value) >= 0)
                                    {
                                        queryStart = scan + 2;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                if ((alias == null && aliasParameterIndex < 0) || queryStart < 0) continue;
                int roundDepth = 0, squareDepth = 0, curlyDepth = 0;
                queryEnd = queryStart;
                while (queryEnd < range.CloseIndex)
                {
                    if (Is(queryEnd, "(")) roundDepth++;
                    else if (Is(queryEnd, ")"))
                    {
                        if (roundDepth == 0 && squareDepth == 0 && curlyDepth == 0) break;
                        roundDepth--;
                    }
                    else if (Is(queryEnd, "[")) squareDepth++;
                    else if (Is(queryEnd, "]")) squareDepth--;
                    else if (Is(queryEnd, "{")) curlyDepth++;
                    else if (Is(queryEnd, "}"))
                    {
                        if (roundDepth == 0 && squareDepth == 0 && curlyDepth == 0) break;
                        curlyDepth--;
                    }
                    if (roundDepth == 0 && squareDepth == 0 && curlyDepth == 0 && Is(queryEnd, ",")) break;
                    queryEnd++;
                }
                if (alias != null) AddExpressionRoute(alias, queryStart, queryEnd, range);
                else
                {
                    List<FaModelRoute> routes;
                    if (!parameterizedModelRoutes.TryGetValue(range.Name, out routes)) { routes = new List<FaModelRoute>(); parameterizedModelRoutes[range.Name] = routes; }
                    FaModelRoute route = new FaModelRoute();
                    route.ParameterIndex = aliasParameterIndex;
                    route.QueryStart = queryStart;
                    route.QueryEnd = queryEnd;
                    route.QueryParameterIndex = (queryEnd == queryStart + 1 && K(queryStart) == "word") ? Array.IndexOf(range.Parameters, tokens[queryStart].Value) : -1;
                    route.Range = range;
                    routes.Add(route);
                }
                if (alias != null && queryEnd == queryStart + 1 && K(queryStart) == "word")
                {
                    int parameterIndex = Array.IndexOf(range.Parameters, tokens[queryStart].Value);
                    if (parameterIndex >= 0)
                    {
                        Dictionary<int, string> byParameter;
                        if (!wrapperParameterRoutes.TryGetValue(range.Name, out byParameter)) { byParameter = new Dictionary<int, string>(); wrapperParameterRoutes[range.Name] = byParameter; }
                        byParameter[parameterIndex] = alias;
                    }
                }
            }
        }
        foreach (KeyValuePair<string, List<FaModelRoute>> wrapper in parameterizedModelRoutes)
        {
            // Minified bundles reuse short names, so an unrelated `zl(...)` must not be taken for this wrapper.
            if (FaOptions.Improved && functionRanges.Count(f => string.Equals(f.Name, wrapper.Key, StringComparison.Ordinal)) != 1) continue;
            foreach (int index in CallSites(wrapper.Key))
            {
                if (index >= tokens.Count - 2) continue;
                if (!Is(index, wrapper.Key) || !Is(index + 1, "(") || (index > 0 && Is(index - 1, "function"))) continue;
                if (FaOptions.Improved && !CIs(index, wrapper.Key)) continue;
                FaArg[] arguments = ArgumentRanges(index + 1);
                FaRange callerRange = FunctionAt(tokens[index].Start);
                foreach (FaModelRoute route in wrapper.Value)
                {
                    if (route.ParameterIndex >= arguments.Length) continue;
                    FaArg aliasArgument = arguments[route.ParameterIndex];
                    if (aliasArgument.End != aliasArgument.Start + 1) continue;
                    string alias = ResolveAlias(aliasArgument.Start);
                    if (alias == null) continue;
                    if (route.QueryParameterIndex >= 0 && route.QueryParameterIndex < arguments.Length)
                    {
                        FaArg queryArgument = arguments[route.QueryParameterIndex];
                        AddExpressionRoute(alias, queryArgument.Start, queryArgument.End, callerRange);
                    }
                    else AddExpressionRoute(alias, route.QueryStart, route.QueryEnd, route.Range);
                }
            }
        }
        foreach (KeyValuePair<string, Dictionary<int, string>> wrapper in wrapperParameterRoutes)
        {
            foreach (int index in CallSites(wrapper.Key))
            {
                if (index >= tokens.Count - 2) continue;
                if (!Is(index, wrapper.Key) || !Is(index + 1, "(") || (index > 0 && Is(index - 1, "function"))) continue;
                FaRange range = FunctionAt(tokens[index].Start);
                int argumentIndex = 0;
                foreach (FaArg argument in ArgumentRanges(index + 1))
                {
                    string routeAlias;
                    if (wrapper.Value.TryGetValue(argumentIndex, out routeAlias)) AddExpressionRoute(routeAlias, argument.Start, argument.End, range);
                    argumentIndex++;
                }
            }
        }
    }

    Dictionary<string, FaRange> routeFunctions = new Dictionary<string, FaRange>(StringComparer.Ordinal);
    Dictionary<string, string> routeParents = new Dictionary<string, string>(StringComparer.Ordinal);
    Dictionary<string, FaRouteParameter[]> routeParameters = new Dictionary<string, FaRouteParameter[]>(StringComparer.Ordinal);
    Dictionary<string, FaOrderedSet> routeSummaries = new Dictionary<string, FaOrderedSet>(StringComparer.Ordinal);
    Dictionary<string, FaArg> routeDeclarations = new Dictionary<string, FaArg>(StringComparer.Ordinal);
    Dictionary<string, List<string>> routeBuilders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    Dictionary<string, FaOrderedSet> routeBuilderQueries = new Dictionary<string, FaOrderedSet>(StringComparer.Ordinal);
    Dictionary<string, List<FaArg>> routeReturns = new Dictionary<string, List<FaArg>>(StringComparer.Ordinal);
    Dictionary<string, HashSet<string>> routeShadowedParameters = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    Dictionary<string, FaRouteNode> routeExpressions = new Dictionary<string, FaRouteNode>(StringComparer.Ordinal);
    Queue<FaRouteNode> routePendingExpressions = new Queue<FaRouteNode>();
    Queue<FaRouteValue> routePendingValues = new Queue<FaRouteValue>();
    Dictionary<int, string> routeScopeCache = new Dictionary<int, string>();

    string RouteScope(int position)
    {
        string scope;
        if (!routeScopeCache.TryGetValue(position, out scope))
        {
            FaRange owner = FunctionAt(position);
            scope = owner != null ? owner.Start.ToString() : "-1";
            routeScopeCache[position] = scope;
        }
        return scope;
    }

    FaRouteSymbol<T> FindRouteSymbol<T>(string name, string scope, Dictionary<string, T> table)
    {
        while (true)
        {
            string key = scope + "\0" + name;
            T value;
            if (table.TryGetValue(key, out value)) return new FaRouteSymbol<T> { Scope = scope, Value = value };
            if (scope == "-1") return null;
            scope = routeParents[scope];
        }
    }

    FaRouteNode GetRouteExpression(int start, int end, string scope, string kind)
    {
        string key = scope + "\0" + kind + "\0" + start + ":" + end;
        FaRouteNode node;
        if (!routeExpressions.TryGetValue(key, out node))
        {
            node = new FaRouteNode();
            node.Key = key;
            node.Start = start;
            node.End = end;
            node.Scope = scope;
            node.Kind = kind;
            routeExpressions[key] = node;
            routePendingExpressions.Enqueue(node);
        }
        return node;
    }

    void AddRouteValue(FaRouteNode node, string value)
    {
        if (node.ValueSet.Add(value))
        {
            node.Values.Add(value);
            routePendingValues.Enqueue(new FaRouteValue { Node = node, Value = value });
        }
    }

    void AddRouteDependency(FaRouteNode parent, FaRouteNode child, bool queriesOnly)
    {
        bool existing;
        if (!child.Dependents.TryGetValue(parent.Key, out existing)) child.Dependents[parent.Key] = queriesOnly;
        else if (!queriesOnly) child.Dependents[parent.Key] = false;
        foreach (string value in child.Values.ToArray())
        {
            if (!child.Dependents[parent.Key] || value.StartsWith("query|", StringComparison.Ordinal)) AddRouteValue(parent, value);
        }
    }

    List<string> GetRouteValues(int start, int end, string scope, string kind)
    {
        if (start >= end) return new List<string>();
        FaRouteNode root = GetRouteExpression(start, end, scope, kind);
        // Build each expression once; cyclic dependencies converge by propagating only new facts.
        while (routePendingExpressions.Count > 0)
        {
            FaRouteNode node = routePendingExpressions.Dequeue();
            if (node.Kind == "alias")
            {
                if (node.End != node.Start + 1)
                {
                    if (FaOptions.Improved) AddConditionalAliases(node);
                    continue;
                }
                if (IsStringValue(node.Start))
                {
                    if (IdentifierValue.IsMatch(tokens[node.Start].Value)) AddRouteValue(node, "alias|" + tokens[node.Start].Value);
                    continue;
                }
            }
            for (int cursor = node.Start; cursor < node.End; cursor++)
            {
                FaTok token = tokens[cursor];
                if (node.Kind == "query" && (token.Kind == "string" || token.Kind == "template"))
                {
                    FaQuery[] contained;
                    if (queriesByToken.TryGetValue(cursor, out contained))
                    {
                        foreach (FaQuery query in contained) AddRouteValue(node, "query|" + query.Start);
                    }
                }
                if (token.Kind != "word" || (cursor > node.Start && In(cursor - 1, ".", "?."))) continue;
                HashSet<string> shadowed;
                if (routeShadowedParameters.TryGetValue(node.Scope, out shadowed) && shadowed.Contains(token.Value)) continue;
                int parameterIndex = -1;
                FaRouteParameter[] parameters;
                if (routeParameters.TryGetValue(node.Scope, out parameters))
                {
                    for (int p = 0; p < parameters.Length; p++)
                    {
                        if (string.Equals(parameters[p].Name, token.Value, StringComparison.Ordinal)) { parameterIndex = p; break; }
                    }
                }
                if (parameterIndex >= 0)
                {
                    AddRouteValue(node, "parameter|" + parameterIndex);
                    continue;
                }
                FaRouteSymbol<FaArg> declaration = FindRouteSymbol<FaArg>(token.Value, node.Scope, routeDeclarations);
                if (declaration != null && hasConnectorForwarder && node.Kind == "query" && CIs(cursor + 1, "("))
                {
                    FaNameDecl actual = ResolveName(token.Value, token.Start);
                    if (actual != null && actual.Keyword == "function") declaration = null;
                }
                if (declaration != null)
                {
                    FaRouteNode child = GetRouteExpression(declaration.Value.Start, declaration.Value.End, declaration.Scope, node.Kind);
                    AddRouteDependency(node, child, false);
                    continue;
                }
                if (node.Kind == "query" && cursor + 1 < node.End && Is(cursor + 1, "("))
                {
                    FaRouteSymbol<List<string>> builder = FindRouteBuilder(token, node.Scope);
                    if (builder != null && builder.Value.Count == 1)
                    {
                        string builderScope = builder.Value[0];
                        FaOrderedSet builderQueries;
                        if (routeBuilderQueries.TryGetValue(builderScope, out builderQueries))
                        {
                            foreach (string value in builderQueries.Items.ToArray()) AddRouteValue(node, value);
                        }
                        List<FaArg> returns;
                        if (routeReturns.TryGetValue(builderScope, out returns))
                        {
                            foreach (FaArg returnRange in returns)
                            {
                                if (returnRange.Start >= returnRange.End) continue;
                                FaRouteNode returnChild = GetRouteExpression(returnRange.Start, returnRange.End, builderScope, "query");
                                AddRouteDependency(node, returnChild, true);
                            }
                        }
                    }
                }
            }
        }
        while (routePendingValues.Count > 0)
        {
            FaRouteValue entry = routePendingValues.Dequeue();
            foreach (KeyValuePair<string, bool> dependent in entry.Node.Dependents.ToArray())
            {
                if (!dependent.Value || entry.Value.StartsWith("query|", StringComparison.Ordinal)) AddRouteValue(routeExpressions[dependent.Key], entry.Value);
            }
        }
        return new List<string>(root.Values);
    }

    List<string> ResolveRouteArgument(string value, FaRouteCall call, string kind)
    {
        List<string> result = new List<string>();
        if (!value.StartsWith("parameter|", StringComparison.Ordinal)) { result.Add(value); return result; }
        int index = int.Parse(value.Substring(10));
        if (index < call.Arguments.Length)
        {
            FaArg argument = call.Arguments[index];
            if (argument.Start < argument.End && !(argument.End == argument.Start + 1 && CIs(argument.Start, "undefined")))
            {
                return GetRouteValues(argument.Start, argument.End, call.Caller, kind);
            }
        }
        FaRouteParameter[] calleeParameters;
        if (routeParameters.TryGetValue(call.Callee, out calleeParameters) && index < calleeParameters.Length)
        {
            FaArg defaultRange = calleeParameters[index].Default;
            if (defaultRange != null) return GetRouteValues(defaultRange.Start, defaultRange.End, routeParents[call.Callee], kind);
        }
        return result;
    }

    // Require the same simple test in the same descriptor. Independent switches stay separate.
    bool SplitSelector(FaArg range, out string test, out FaArg left, out FaArg right)
    {
        test = "";
        left = right = null;
        int i = range.Start;
        if (K(i) != "word") return false;
        test = V(i++);
        while (i + 1 < range.End && CIs(i, ".") && K(i + 1) == "word")
        {
            test += "." + V(i + 1);
            i += 2;
        }
        if (!CIs(i, "?") || i + 3 >= range.End) return false;
        int colon = -1;
        for (int p = i + 1; p < range.End; p++)
        {
            if (K(p) != "punct") continue;
            int close = FindClose(p);
            if (close > p && close < range.End) { p = close; continue; }
            if (CIs(p, "?")) return false;
            if (CIs(p, ":")) { if (colon >= 0) return false; colon = p; }
        }
        if (colon < i + 2 || colon + 1 >= range.End) return false;
        left = new FaArg { Start = i + 1, End = colon };
        right = new FaArg { Start = colon + 1, End = range.End };
        return true;
    }

    bool PairSelectors(FaArg alias, FaArg dax, string scope)
    {
        string a, b;
        FaArg yes, no, qYes, qNo;
        if (!SplitSelector(alias, out a, out yes, out no) || !SplitSelector(dax, out b, out qYes, out qNo) || a != b)
            return false;
        if (yes.End != yes.Start + 1 || no.End != no.Start + 1 || !IsStringValue(yes.Start) || !IsStringValue(no.Start))
            return false;
        var trueQueries = GetRouteValues(qYes.Start, qYes.End, scope, "query");
        var falseQueries = GetRouteValues(qNo.Start, qNo.End, scope, "query");
        if (trueQueries.Count == 0 || falseQueries.Count == 0 ||
            trueQueries.Concat(falseQueries).Any(x => !x.StartsWith("query|", StringComparison.Ordinal))) return false;
        foreach (string value in trueQueries) queryAliases[int.Parse(value.Substring(6))].Add(V(yes.Start));
        foreach (string value in falseQueries) queryAliases[int.Parse(value.Substring(6))].Add(V(no.Start));
        foreach (string value in trueQueries.Concat(falseQueries)) branchSites.Add(int.Parse(value.Substring(6)));
        return true;
    }
    HashSet<int> branchSites = new HashSet<int>();
    HashSet<int> overrideSites = new HashSet<int>();

    // Bind static result keys only within the descriptor supplying the query. These hints
    // can help a user locate an output. They never create additional model objects.
    void ReadResultLabels(FaArg meta, List<string> sites)
    {
        if (meta.Start >= meta.End || !sites.Any(s => s.StartsWith("query|", StringComparison.Ordinal))) return;
        int start = meta.Start;
        if (K(start) == "word" && meta.End == start + 1)
        {
            FaRouteSymbol<FaArg> decl = FindRouteSymbol<FaArg>(V(start), RouteScope(tokens[start].Start), routeDeclarations);
            if (decl == null || decl.Value.End != FindClose(decl.Value.Start) + 1) return;
            int owner = FindLiteralDeclaration(V(start), tokens[start].Start);
            if (owner < 0 || owner + 2 != decl.Value.Start) return;
            start = decl.Value.Start;
        }
        else if (meta.End != FindClose(start) + 1) return;
        if (!CIs(start, "{")) return;
        foreach (var member in StaticProperties(start))
        {
            string key = member.Key;
            if (key.IndexOf('[') < 0 || !key.EndsWith("]", StringComparison.Ordinal) || key.Length > 1024) continue;
            string label = PropertyText(StaticProperties(member.Value), "displayName");
            if (label.Length == 0 || label.Length > 1024) continue;
            foreach (string site in sites)
            {
                if (!site.StartsWith("query|", StringComparison.Ordinal)) continue;
                int position = int.Parse(site.Substring(6));
                List<string[]> labels;
                if (!resultLabels.TryGetValue(position, out labels)) resultLabels[position] = labels = new List<string[]>();
                if (labels.Count < 512) labels.Add(new string[] { key, label });
            }
        }
    }
    Dictionary<int,List<string[]>> resultLabels = new Dictionary<int,List<string[]>>();

    // Only accept a complete two-literal selector. Both branches are candidates, even if
    // the test looks constant. The environment performing the extraction never runs app code.
    void AddConditionalAliases(FaRouteNode node)
    {
        int first = node.Start, end = node.End;
        if (K(first) == "word" && CIs(first + 1, "(") && FindClose(first + 1) == end - 1)
        {
            FaRouteParameter[] args;
            if (routeParameters.TryGetValue(node.Scope, out args) && args.Any(p => p.Name == V(first))) return;
            FaRouteSymbol<List<string>> callee = FindRouteSymbol<List<string>>(V(first), node.Scope, routeBuilders);
            if (callee == null || callee.Value.Count != 1) return;
            FaRange fn = routeFunctions[callee.Value[0]];
            if (!CIs(fn.OpenIndex + 1, "return")) return;
            first = fn.OpenIndex + 2;
            end = fn.CloseIndex;
            if (CIs(end - 1, ";")) end--;
        }
        if (end - first < 5 || !CIs(end - 4, "?") || !CIs(end - 2, ":") ||
            !IsStringValue(end - 3) || !IsStringValue(end - 1)) return;
        for (int i = first; i < end - 4; i++)
            if (K(i) == "punct" && CIn(i, "?", ":", ";", ",")) return;
        string left = V(end - 3), right = V(end - 1);
        if (left.Length == 0 || right.Length == 0 || left.Contains("\0") || right.Contains("\0")) return;
        AddRouteValue(node, "alias|" + left);
        AddRouteValue(node, "alias|" + right);
    }

    bool hasConnectorForwarder;

    // Anonymous library closures often reuse the short names of app functions.
    // Follow duplicate names only if the block-aware declaration resolver proves one owner.
    FaRouteSymbol<List<string>> FindRouteBuilder(FaTok token, string scope)
    {
        FaRouteSymbol<List<string>> candidates = FindRouteSymbol<List<string>>(token.Value, scope, routeBuilders);
        if (candidates == null || candidates.Value.Count <= 1 || !hasConnectorForwarder) return candidates;
        FaNameDecl declaration = ResolveName(token.Value, token.Start);
        if (declaration == null || declaration.Keyword != "function") return null;
        string key = tokens[declaration.Index - 1].Start.ToString();
        if (!candidates.Value.Contains(key)) return null;
        return new FaRouteSymbol<List<string>> { Scope = candidates.Scope, Value = new List<string> { key } };
    }

    // Recognize a wrapper that selects a connector by parameter and forwards another
    // parameter to that same client's executeQuery. Reuse the existing scoped call graph.
    void AddConnectorCall(int call, string scope)
    {
        FaRouteParameter[] args;
        if (!routeParameters.TryGetValue(scope, out args) || args.Length < 2 ||
            !CIs(call - 1, ".") || K(call - 2) != "word" || !CIs(call + 1, "(") ||
            !CIs(call + 2, "{") || !CIs(call + 3, "query") || !CIs(call + 4, ":") ||
            K(call + 5) != "word" || !CIs(call + 6, "}")) return;
        int queryIndex = Array.FindIndex(args, p => p.Name == V(call + 5));
        if (queryIndex < 0) return;
        int start = routeFunctions[scope].OpenIndex + 1;
        string client = V(call - 2);
        for (int i = call - 3; i >= start; i--)
        {
            if (!CIs(i, client) || !CIs(i + 1, "=") || K(i) != "word" || RouteScope(tokens[i].Start) != scope) continue;
            if (K(i + 2) != "word" || !CIs(i + 3, "[") || K(i + 4) != "word" || !CIs(i + 5, "]") ||
                !CIn(i + 6, ";", ",", "}")) return;
            int aliasIndex = Array.FindIndex(args, p => p.Name == V(i + 4));
            if (aliasIndex < 0 || aliasIndex == queryIndex) return;
            FaArg source;
            if (!routeDeclarations.TryGetValue(scope + "\0" + V(i + 2), out source) ||
                !CIs(source.End - 2, ".") || !CIs(source.End - 1, "connectors")) return;
            hasConnectorForwarder = true;
            routeSummaries[scope].Add("parameter|" + aliasIndex + "\0parameter|" + queryIndex);
            return;
        }
    }

    // Tracks query and connection parameters together through Rayfin hooks, including declared defaults and
    // explicit per-call overrides.
    void AddConnectionRoutes()
    {
        foreach (FaRange function in functionRanges)
        {
            string key = function.Start.ToString();
            routeFunctions[key] = function;
            string parent = functionParents[key];
            routeParents[key] = parent;
            string builderKey = parent + "\0" + function.Name;
            List<string> builderList;
            if (!routeBuilders.TryGetValue(builderKey, out builderList)) { builderList = new List<string>(); routeBuilders[builderKey] = builderList; }
            builderList.Add(key);
            routeSummaries[key] = new FaOrderedSet();
            List<FaRouteParameter> parameters = new List<FaRouteParameter>();
            bool supported = true;
            foreach (FaArg argument in ArgumentRanges(function.ParameterOpen))
            {
                if (argument.Start == argument.End) continue;
                if (K(argument.Start) != "word" || (argument.End > argument.Start + 1 && !Is(argument.Start + 1, "=")))
                {
                    supported = false;
                    break;
                }
                FaArg defaultRange = argument.End > argument.Start + 1 ? new FaArg { Start = argument.Start + 2, End = argument.End } : null;
                parameters.Add(new FaRouteParameter { Name = tokens[argument.Start].Value, Default = defaultRange });
            }
            if (supported) routeParameters[key] = parameters.ToArray();
            else
            {
                // Local expressions are still usable, but unsupported bindings must shadow outer symbols.
                HashSet<string> shadowed = new HashSet<string>(StringComparer.Ordinal);
                foreach (string name in function.Parameters) shadowed.Add(name);
                routeShadowedParameters[key] = shadowed;
            }
        }
        for (int index = 0; index < tokens.Count - 1; index++)
        {
            if (K(index) != "word" || !CIs(index, "return")) continue;
            string scope = RouteScope(tokens[index].Start);
            if (!routeFunctions.ContainsKey(scope)) continue;
            List<FaArg> returns;
            if (!routeReturns.TryGetValue(scope, out returns)) { returns = new List<FaArg>(); routeReturns[scope] = returns; }
            returns.Add(new FaArg { Start = index + 1, End = valueEndByStart[index + 1] });
        }
        for (int index = 1; index < tokens.Count - 2; index++)
        {
            if (K(index) != "word" || !Is(index + 1, "=") || !(CIn(index - 1, "const", "let", "var") || CIs(index - 1, ","))) continue;
            string scope = RouteScope(tokens[index].Start);
            if (scope != "-1" && index < routeFunctions[scope].OpenIndex) continue;
            routeDeclarations[scope + "\0" + tokens[index].Value] = new FaArg { Start = index + 2, End = valueEndByStart[index + 2] };
        }
        foreach (FaQuery query in ordered)
        {
            string owner = RouteScope(query.Start);
            if (owner == "-1") continue;
            FaOrderedSet owned;
            if (!routeBuilderQueries.TryGetValue(owner, out owned)) { owned = new FaOrderedSet(); routeBuilderQueries[owner] = owned; }
            owned.Add("query|" + query.Start);
        }
        for (int index = 0; index < tokens.Count - 4; index++)
        {
            if (FaOptions.Improved && K(index) == "word" && CIs(index, "executeQuery"))
                AddConnectorCall(index, RouteScope(tokens[index].Start));
            if (K(index) != "punct" || !Is(index, "{")) continue;
            string scope = RouteScope(tokens[index].Start);
            if (!routeSummaries.ContainsKey(scope) && !(FaOptions.Improved && scope == "-1" &&
                (CIs(index + 1, "connection") || CIs(index + 1, "query")))) continue;
            Dictionary<string, FaArg> properties = new Dictionary<string, FaArg>(StringComparer.Ordinal);
            int cursor = index + 1;
            bool closed = false, mayOverride = false;
            while (cursor < tokens.Count)
            {
                if (Is(cursor, "}")) { closed = true; break; }
                if (FaOptions.Improved && Is(cursor, ".") && Is(cursor + 1, ".") && Is(cursor + 2, "."))
                {
                    // A later spread may replace either property at runtime.
                    if (properties.ContainsKey("connection") || properties.ContainsKey("query")) mayOverride = true;
                    cursor = valueEndByStart[cursor + 3];
                    if (cursor < tokens.Count && Is(cursor, ",")) cursor++;
                    else if (cursor >= tokens.Count || !Is(cursor, "}")) break;
                    continue;
                }
                if (K(cursor) != "word" && K(cursor) != "string") break;
                string name = tokens[cursor].Value;
                int start, end;
                if (cursor + 1 < tokens.Count && Is(cursor + 1, ":")) { start = cursor + 2; end = valueEndByStart[start]; }
                else { start = cursor; end = cursor + 1; }
                if (properties.ContainsKey(name)) break;
                properties[name] = new FaArg { Start = start, End = end };
                cursor = end;
                if (cursor < tokens.Count && Is(cursor, ",")) cursor++;
                else if (cursor >= tokens.Count || !Is(cursor, "}")) break;
            }
            if (!closed || !properties.ContainsKey("connection") || !properties.ContainsKey("query")) continue;
            FaArg aliasRange = properties["connection"];
            FaArg queryRange = properties["query"];
            List<string> aliases = GetRouteValues(aliasRange.Start, aliasRange.End, scope, "alias");
            List<string> queryValues = GetRouteValues(queryRange.Start, queryRange.End, scope, "query");
            if (FaOptions.Improved)
            {
                if (mayOverride)
                    foreach (string key in queryValues)
                        if (key.StartsWith("query|", StringComparison.Ordinal)) overrideSites.Add(int.Parse(key.Substring(6)));
                if (properties.ContainsKey("columnMetadata") && !mayOverride) ReadResultLabels(properties["columnMetadata"], queryValues);
                if (!mayOverride && aliases.Count == 2 && PairSelectors(aliasRange, queryRange, scope)) continue;
            }
            foreach (string alias in aliases)
            {
                foreach (string queryValue in queryValues)
                {
                    if (alias.StartsWith("alias|", StringComparison.Ordinal) && queryValue.StartsWith("query|", StringComparison.Ordinal))
                    {
                        queryAliases[int.Parse(queryValue.Substring(6))].Add(alias.Substring(6));
                    }
                    else if (routeSummaries.ContainsKey(scope)) routeSummaries[scope].Add(alias + "\0" + queryValue);
                }
            }
        }
        Dictionary<string, List<FaRouteCall>> callsByCallee = new Dictionary<string, List<FaRouteCall>>(StringComparer.Ordinal);
        HashSet<string> wrapperNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in routeParameters.Keys) wrapperNames.Add(routeFunctions[key].Name);
        for (int index = 0; index < tokens.Count - 2; index++)
        {
            FaTok token = tokens[index];
            if (token.Kind != "word" || !wrapperNames.Contains(token.Value) || !Is(index + 1, "(") ||
                (index > 0 && CIn(index - 1, "function", ".", "?."))) continue;
            string scope = RouteScope(token.Start);
            FaRouteSymbol<List<string>> builder = FindRouteBuilder(token, scope);
            if (builder != null && builder.Value.Count == 1 && routeSummaries.ContainsKey(builder.Value[0]))
            {
                string callee = builder.Value[0];
                List<FaRouteCall> calls;
                if (!callsByCallee.TryGetValue(callee, out calls)) { calls = new List<FaRouteCall>(); callsByCallee[callee] = calls; }
                calls.Add(new FaRouteCall { Caller = scope, Callee = callee, Arguments = ArgumentRanges(index + 1) });
            }
        }
        Queue<KeyValuePair<string, string>> pendingRoutes = new Queue<KeyValuePair<string, string>>();
        foreach (KeyValuePair<string, FaOrderedSet> summary in routeSummaries)
        {
            foreach (string route in summary.Value.Items.ToArray()) pendingRoutes.Enqueue(new KeyValuePair<string, string>(summary.Key, route));
        }
        while (pendingRoutes.Count > 0)
        {
            KeyValuePair<string, string> entry = pendingRoutes.Dequeue();
            string[] pair = entry.Value.Split('\0');
            List<FaRouteCall> calls;
            if (!callsByCallee.TryGetValue(entry.Key, out calls)) continue;
            foreach (FaRouteCall call in calls)
            {
                List<string> aliases = ResolveRouteArgument(pair[0], call, "alias");
                List<string> queryValues = ResolveRouteArgument(pair[1], call, "query");
                foreach (string alias in aliases)
                {
                    foreach (string queryValue in queryValues)
                    {
                        if (alias.StartsWith("alias|", StringComparison.Ordinal) && queryValue.StartsWith("query|", StringComparison.Ordinal))
                        {
                            queryAliases[int.Parse(queryValue.Substring(6))].Add(alias.Substring(6));
                        }
                        else if (routeSummaries.ContainsKey(call.Caller))
                        {
                            string route = alias + "\0" + queryValue;
                            if (routeSummaries[call.Caller].Add(route)) pendingRoutes.Enqueue(new KeyValuePair<string, string>(call.Caller, route));
                        }
                    }
                }
            }
        }
    }

    // The textual heuristics can attach an unrelated call's alias, so they run only when the structured trace
    // (explicit connection/model properties and traced parameters) found no model.
    void ApplyAliasHeuristics()
    {
        Regex modelObject = new Regex(@"model\s*:\s*[""'](?<route>[a-zA-Z_$][\w$]*)[""']\s*,\s*dax\s*:\s*$", RegexOptions.CultureInvariant);
        Regex assignmentPattern = new Regex(@"(?<symbol>[a-zA-Z_$][\w$]*)\s*=", RegexOptions.CultureInvariant);
        Regex firstAlias = new Regex(@"\G\s*[""'](?<route>[a-zA-Z_$][\w$]*)[""']\s*,", RegexOptions.CultureInvariant);
        Dictionary<string, FaOrderedSet> ownerAliasCache = new Dictionary<string, FaOrderedSet>(StringComparer.Ordinal);
        Dictionary<string, MatchCollection> routeMatchCache = new Dictionary<string, MatchCollection>(StringComparer.Ordinal);
        Dictionary<string, List<FaSourceCall>> sourceCallsByName = null;
        foreach (FaQuery query in ordered)
        {
            int queryPrefixStart = Math.Max(0, query.Start - 500);
            string queryPrefix = src.Substring(queryPrefixStart, query.Start - queryPrefixStart);
            FaOrderedSet aliasSet = queryAliases[query.Start];
            MatchCollection modelObjectMatches = modelObject.Matches(queryPrefix);
            if (modelObjectMatches.Count > 0) aliasSet.Add(modelObjectMatches[modelObjectMatches.Count - 1].Groups["route"].Value);
            bool heuristicFallback = aliasSet.Count == 0;
            MatchCollection wrapperMatches = WrapperCall.Matches(queryPrefix);
            if (heuristicFallback && wrapperMatches.Count > 0) aliasSet.Add(wrapperMatches[wrapperMatches.Count - 1].Groups["route"].Value);
            string owner = queryOwnerByStart[query.Start];
            if (heuristicFallback && owner.Length > 0 && !owner.StartsWith("query_", StringComparison.OrdinalIgnoreCase))
            {
                FaOrderedSet ownerAliases;
                if (!ownerAliasCache.TryGetValue(owner, out ownerAliases))
                {
                    ownerAliases = new FaOrderedSet();
                    if (sourceCallsByName == null)
                    {
                        sourceCallsByName = new Dictionary<string, List<FaSourceCall>>(StringComparer.Ordinal);
                        foreach (Match callMatch in Regex.Matches(src, @"(?<![\w$])(?<name>[a-zA-Z_$][\w$]*)\s*\("))
                        {
                            string name = callMatch.Groups["name"].Value;
                            List<FaSourceCall> sourceCalls;
                            if (!sourceCallsByName.TryGetValue(name, out sourceCalls)) { sourceCalls = new List<FaSourceCall>(); sourceCallsByName[name] = sourceCalls; }
                            Match aliasMatch = firstAlias.Match(src, callMatch.Index + callMatch.Length);
                            sourceCalls.Add(new FaSourceCall { Index = callMatch.Index, Alias = aliasMatch.Groups["route"].Value });
                        }
                    }
                    List<FaSourceCall> ownerCalls;
                    if (sourceCallsByName.TryGetValue(owner, out ownerCalls))
                    {
                        foreach (FaSourceCall ownerCall in ownerCalls)
                        {
                            if (ownerCall.Alias.Length > 0) ownerAliases.Add(ownerCall.Alias);
                            int assignmentStart = Math.Max(0, ownerCall.Index - 600);
                            string assignmentPrefix = src.Substring(assignmentStart, ownerCall.Index - assignmentStart);
                            MatchCollection assignmentMatches = assignmentPattern.Matches(assignmentPrefix);
                            if (assignmentMatches.Count == 0) continue;
                            string symbol = assignmentMatches[assignmentMatches.Count - 1].Groups["symbol"].Value;
                            MatchCollection routeMatches;
                            if (!routeMatchCache.TryGetValue(symbol, out routeMatches))
                            {
                                string routePattern = @"connection\s*:\s*[""'](?<route>[a-zA-Z_$][\w$]*)[""']\s*,\s*query\s*:\s*" + Regex.Escape(symbol) + @"(?![\w$])";
                                routeMatches = Regex.Matches(src, routePattern);
                                routeMatchCache[symbol] = routeMatches;
                            }
                            foreach (Match routeMatch in routeMatches) ownerAliases.Add(routeMatch.Groups["route"].Value);
                        }
                    }
                    ownerAliasCache[owner] = ownerAliases;
                }
                foreach (string alias in ownerAliases.Items) aliasSet.Add(alias);
            }
            query.ConnectionAliases = FaPs.SortedIgnoreCase(aliasSet.Items);
            if (overrideSites.Contains(query.Start)) query.RouteCondition = "Possible spread override";
            else if (branchSites.Contains(query.Start)) query.RouteCondition = "Paired conditional";
            resultLabels.TryGetValue(query.Start, out query.ResultLabels);
        }
    }



}

class FaAsset
{
    public Uri Uri;
    public string Path;
    public FaCatalog Catalog;
    public string DeferredSource;
}

// Port of Get-FabricAppDaxAssetScan: a cheap check that a script holds DAX-shaped text before it is parsed.
static class FaAssetScan
{
    const string EscapeText = @"\\(?:(?<continuation>\r\n)|u\{(?<hex>[0-9a-fA-F]{1,6})\}|u(?<hex>[0-9a-fA-F]{4})|x(?<hex>[0-9a-fA-F]{2})|(?<escaped>[\s\S]))";
    static readonly Regex Escapes = new Regex(EscapeText, RegexOptions.CultureInvariant);
    static readonly Regex References = new Regex(@"[""'`](?<path>(?:\.{0,2}/|https://)[^""'`\s]+\.m?js(?:\?[^""'`\s]*)?)[""'`]", RegexOptions.CultureInvariant);
    static readonly Regex DaxHeader = new Regex(@"(?i)\bEVALUATE\b(?=\s|/\*|--|\$\{|['""\[(])|\bDEFINE\b(?=\s|/\*|--|\$\{)", RegexOptions.CultureInvariant);
    static readonly Regex ModelOrField = new Regex(@"\b(?:semanticModels|field)[""']?\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Literal = new Regex(@"""(?<text>(?:\\[\s\S]|[^""\\\r\n])*)""|'(?<text>(?:\\[\s\S]|[^'\\\r\n])*)'|`(?<text>(?:\\[\s\S]|[^`\\])*)`", RegexOptions.CultureInvariant);
    static readonly Regex EscapeHint = new Regex(@"\\[ux]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Measure = new Regex(@"^\[[A-Za-z_][^\]\r\n]*\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex NotMeasure = new Regex(@"^\[object\s|[""'=\\<>]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex QuotedTable = new Regex(@"'[^'\r\n]+'\s*\[", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Reference = new Regex(@"(?<![\w'\]])\[[A-Za-z_][^\]\r\n]*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex DaxCall = new Regex(@"(?<![\w.])[A-Z][A-Z0-9.]{2,}\s*\(", RegexOptions.CultureInvariant);

    static string Decode(Match match)
    {
        if (match.Groups["continuation"].Success) return "";
        if (match.Groups["hex"].Success)
        {
            int code = Convert.ToInt32(match.Groups["hex"].Value, 16);
            if (code <= 65535) return ((char)code).ToString();
            if (code <= 1114111) return char.ConvertFromUtf32(code);
            return match.Value;
        }
        string escaped = match.Groups["escaped"].Value;
        if (FaPs.In(escaped, "n", "r", "t", "f", "v")) return " ";
        if (escaped == "\r" || escaped == "\n") return "";
        return escaped;
    }

    public static bool NeedsParsing(string source)
    {
        string text = Escapes.Replace(source, new MatchEvaluator(Decode));
        bool needsParsing = DaxHeader.IsMatch(text) || ModelOrField.IsMatch(text) || (text.Contains("visuals") && text.Contains("fields"));
        if (needsParsing || (FaOptions.Improved && text.IndexOf("EVALUATE", StringComparison.OrdinalIgnoreCase) >= 0 &&
            (text.Contains(".join(") || text.Contains("+")))) return true;
        // Inspect literals cheaply rather than mistaking JavaScript's define() or array indexing for DAX.
        foreach (Match literal in Literal.Matches(source))
        {
            string candidate = literal.Groups["text"].Value;
            if (candidate.IndexOf('[') < 0 && !EscapeHint.IsMatch(candidate)) continue;
            candidate = Escapes.Replace(candidate, new MatchEvaluator(Decode));
            if ((Measure.IsMatch(candidate) && !NotMeasure.IsMatch(candidate)) ||
                QuotedTable.IsMatch(candidate) ||
                (Reference.IsMatch(candidate) && DaxCall.IsMatch(candidate)))
            {
                return true;
            }
        }
        return false;
    }
}

// Port of Resolve-FabricAppImportedTemplates. Script files import constants and helpers from shared chunks; after every
// file of an app has been parsed, expand the interpolations that name an imported binding (following re-exports). A name
// the importing file also declares locally (a parameter, for example) is left alone because the use could be either.
class FaImportLinker
{
    Dictionary<string, FaAsset> byUri = new Dictionary<string, FaAsset>(StringComparer.Ordinal);
    Dictionary<string, Dictionary<string, FaBinding>> tables = new Dictionary<string, Dictionary<string, FaBinding>>(StringComparer.Ordinal);
    HashSet<string> building = new HashSet<string>(StringComparer.Ordinal);

    public static void Link(List<FaAsset> assets)
    {
        FaImportLinker linker = new FaImportLinker();
        foreach (FaAsset asset in assets) linker.byUri[asset.Uri.AbsoluteUri] = asset;
        foreach (FaAsset asset in assets)
        {
            FaCatalog catalog = asset.Catalog;
            if (catalog.Imports.Count == 0) continue;
            Dictionary<string, FaBinding> table = linker.GetTable(asset);
            foreach (FaQuery query in catalog.Queries)
            {
                if (query.Expressions.Count == 0) continue;
                FaTemplateResult result = FaTemplateExpander.Expand(query.Text, query.Start, table);
                if (result.Failed || string.Equals(result.Text, query.Text, StringComparison.Ordinal)) continue;
                query.Text = result.Text.Trim();
                query.Expressions = result.Expressions;
                if (query.Expressions.Count == 0 && string.Equals(query.Evidence, "DynamicTemplate", StringComparison.Ordinal)) query.Evidence = "StaticCandidate";
                if (!string.IsNullOrEmpty(query.UnexpandedSource))
                {
                    // Keep only the notes for names that are still unexpanded.
                    string remaining = string.Join("\n", query.Expressions.ToArray());
                    List<string> kept = new List<string>();
                    foreach (string note in Regex.Split(query.UnexpandedSource, @" \|\| "))
                    {
                        string name = note.Split(new char[] { ' ' }, 2)[0];
                        if (Regex.IsMatch(remaining, @"(?<![\w$.])" + Regex.Escape(name) + @"(?![\w$])")) kept.Add(note);
                    }
                    query.UnexpandedSource = string.Join(" || ", kept.ToArray());
                }
            }
        }
    }

    static void InitializeBindings(FaAsset asset)
    {
        if (asset.Catalog.BindingsDeferred) asset.Catalog = FaParser.Parse(asset.Catalog.DeferredSource, true);
    }

    Dictionary<string, FaBinding> GetTable(FaAsset asset)
    {
        string key = asset.Uri.AbsoluteUri;
        Dictionary<string, FaBinding> existing;
        if (tables.TryGetValue(key, out existing)) return existing;
        InitializeBindings(asset);
        FaCatalog catalog = asset.Catalog;
        Dictionary<string, FaBinding> table = new Dictionary<string, FaBinding>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, FaBinding> pair in catalog.Bindings) table[pair.Key] = pair.Value;
        // A cycle of imports gets only the file's own bindings; the finished table is stored only when complete.
        if (!building.Add(key)) return table;
        try
        {
            HashSet<string> shadowed = new HashSet<string>(catalog.ShadowedNames, StringComparer.Ordinal);
            foreach (FaImport import in catalog.Imports)
            {
                if (table.ContainsKey(import.Local) || shadowed.Contains(import.Local)) continue;
                Uri providerUri;
                try { providerUri = new Uri(asset.Uri, import.From); }
                catch (Exception) { continue; }
                FaAsset provider;
                if (!byUri.TryGetValue(providerUri.AbsoluteUri, out provider)) continue;
                InitializeBindings(provider);
                string exported;
                if (!provider.Catalog.Exports.TryGetValue(import.Name, out exported)) continue;
                Dictionary<string, FaBinding> providerTable = GetTable(provider);
                FaBinding binding;
                if (!providerTable.TryGetValue(exported, out binding)) continue;
                if (FaOptions.Improved)
                {
                    // Only a file-level declaration can be exported.
                    while (binding != null && binding.ScopeEnd >= 0) binding = binding.Next;
                    if (binding == null) continue;
                }
                // Unscoped copy, whose own nested names resolve in the file that defines it.
                FaBinding copy = binding.Copy();
                copy.Next = null;
                copy.Excluded = null;
                copy.ScopeStart = 0;
                copy.ScopeEnd = -1;
                copy.Home = providerTable;
                table[import.Local] = copy;
            }
        }
        finally { building.Remove(key); }
        tables[key] = table;
        return table;
    }
}

// Reads the saved frontend scripts of each requested app, parses them, links imports across files and writes one JSON
// result per app. This replaces the PowerShell parsing loop of Get-FabricAppDaxCapture.
static class FabricAppExtractor
{
    const string Origin = "https://fabric-app.invalid";
    static readonly Regex HtmlHead = new Regex(@"^\s*(?:<!doctype\s+html|<html\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex InlineScript = new Regex(@"<script\b(?<attributes>[^>]*)>(?<body>.*?)</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    static readonly Regex SourceAttribute = new Regex(@"\bsrc\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex BaseElement = new Regex(@"<base\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Run()
    {
        string requestPath = Environment.GetEnvironmentVariable("IMPACTIQ_FABRIC_APP_EXTRACT_REQUEST");
        if (string.IsNullOrEmpty(requestPath)) throw new Exception("IMPACTIQ_FABRIC_APP_EXTRACT_REQUEST is not set.");
        JObject request = JObject.Parse(File.ReadAllText(requestPath));
        JToken strictParity = request["strictParity"];
        FaOptions.Improved = strictParity == null || !(bool)strictParity;
        string outputPath = (string)request["outputPath"];
        JArray apps = new JArray();
        foreach (JToken appToken in (JArray)request["apps"])
        {
            JObject app = (JObject)appToken;
            JObject result = new JObject();
            result["key"] = (string)app["key"];
            try { ProcessApp((string)app["frontendRoot"], (int)app["maxAssets"], result); }
            catch (Exception ex) { result["error"] = ex.Message; }
            apps.Add(result);
        }
        JObject output = new JObject();
        output["apps"] = apps;
        using (StreamWriter file = new StreamWriter(outputPath, false, new UTF8Encoding(false)))
        using (JsonTextWriter writer = new JsonTextWriter(file))
        {
            output.WriteTo(writer);
        }
        return "Fabric App extract wrote " + apps.Count + " app result(s).";
    }

    static JObject QueryJson(FaQuery query)
    {
        JObject json = new JObject();
        json["symbol"] = query.Symbol;
        if (query.Construction.Length > 0) json["construction"] = query.Construction;
        if (query.RouteCondition.Length > 0) json["routeCondition"] = query.RouteCondition;
        if (query.ResultLabels != null) json["resultLabels"] = JArray.FromObject(query.ResultLabels);
        if (query.Placement != null) json["placement"] = query.Placement;
        json["evidence"] = query.Evidence;
        json["text"] = query.Text;
        json["expressions"] = new JArray(query.Expressions.ToArray());
        json["valueExpressions"] = new JArray(query.ValueExpressions.Where(v => query.Expressions.Any(e => e == v || e.Contains("${" + v + "}"))).ToArray());
        if (query.ComposedRows.Count > 0) json["composedRows"] = new JArray(query.ComposedRows.ToArray());
        json["connectionAliases"] = new JArray(query.ConnectionAliases.ToArray());
        json["unexpandedSource"] = query.UnexpandedSource;
        json["start"] = query.Start;
        json["line"] = query.Line;
        json["column"] = query.Column;
        return json;
    }

    static void ProcessApp(string frontendRoot, int maxAssets, JObject result)
    {
        List<string> warnings = new List<string>();
        List<string> messages = new List<string>();
        int assetCount = 0;
        int failedAssets = 0;
        int filteredAssets = 0;
        long scriptChars = 0;
        Stopwatch readWatch = new Stopwatch();
        Stopwatch parseWatch = new Stopwatch();
        Queue<Uri> pending = new Queue<Uri>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string> localAssets = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> files = new List<string>();
        foreach (string file in Directory.EnumerateFiles(frontendRoot, "*", SearchOption.AllDirectories))
        {
            string extension = Path.GetExtension(file);
            if (FaPs.In(extension, ".js", ".mjs", ".cjs") && file.IndexOf("\\node_modules\\", StringComparison.OrdinalIgnoreCase) < 0) files.Add(file);
        }
        foreach (string file in files.OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase))
        {
            string relativePath = file.Substring(frontendRoot.Length + 1);
            string[] segments = relativePath.Split('\\');
            for (int i = 0; i < segments.Length; i++) segments[i] = Uri.EscapeDataString(segments[i]);
            Uri asset = new Uri(new Uri(Origin + "/"), string.Join("/", segments));
            localAssets.Add(asset.AbsoluteUri, file);
            pending.Enqueue(asset);
        }
        string indexPath = Path.Combine(frontendRoot, "index.html");
        if (File.Exists(indexPath))
        {
            string html = File.ReadAllText(indexPath);
            foreach (Match script in InlineScript.Matches(html))
            {
                if (!SourceAttribute.IsMatch(script.Groups["attributes"].Value) && script.Groups["body"].Value.Trim().Length > 0) failedAssets++;
            }
            if (BaseElement.IsMatch(html)) failedAssets++;
        }
        List<FaAsset> assets = new List<FaAsset>();
        while (pending.Count > 0 && assetCount < maxAssets)
        {
            Uri uri = pending.Dequeue();
            if (!seen.Add(uri.AbsoluteUri)) continue;
            if (uri.GetLeftPart(UriPartial.Authority) != Origin || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                failedAssets++;
                continue;
            }
            assetCount++;
            try
            {
                string localPath = localAssets[uri.AbsoluteUri];
                string content;
                readWatch.Start();
                try { content = File.ReadAllText(localPath); }
                finally { readWatch.Stop(); }
                if (HtmlHead.IsMatch(content)) throw new Exception("Expected JavaScript, not HTML.");
                scriptChars += content.Length;
                Stopwatch assetWatch = Stopwatch.StartNew();
                parseWatch.Start();
                FaCatalog catalog;
                bool filtered = false;
                try
                {
                    if (FaAssetScan.NeedsParsing(content)) catalog = FaParser.Parse(content, false);
                    else
                    {
                        filtered = true;
                        filteredAssets++;
                        catalog = new FaCatalog();
                    }
                }
                finally { parseWatch.Stop(); }
                if (assetWatch.Elapsed.TotalSeconds >= 5)
                {
                    messages.Add(string.Format("parsed script '{0}' ({1:N0} KB) in {2:N1}s", Path.GetFileName(localPath), content.Length / 1024.0, assetWatch.Elapsed.TotalSeconds));
                }
                bool deferred = filtered || catalog.BindingsDeferred;
                FaAsset record = new FaAsset();
                record.Uri = uri;
                record.Path = localPath;
                record.Catalog = catalog;
                record.DeferredSource = deferred ? content : null;
                assets.Add(record);
            }
            catch (Exception ex)
            {
                failedAssets++;
                warnings.Add("script '" + uri.GetLeftPart(UriPartial.Path) + "' could not be inspected: " + ex.Message);
            }
        }
        Dictionary<string, FaAsset> catalogByUri = new Dictionary<string, FaAsset>(StringComparer.Ordinal);
        Queue<FaAsset> importPending = new Queue<FaAsset>();
        foreach (FaAsset asset in assets)
        {
            catalogByUri[asset.Uri.AbsoluteUri] = asset;
            if (asset.DeferredSource == null) importPending.Enqueue(asset);
        }
        while (importPending.Count > 0)
        {
            FaAsset consumer = importPending.Dequeue();
            foreach (FaImport import in consumer.Catalog.Imports.ToArray())
            {
                Uri providerUri;
                try { providerUri = new Uri(consumer.Uri, import.From); }
                catch (Exception) { continue; }
                FaAsset provider;
                if (!catalogByUri.TryGetValue(providerUri.AbsoluteUri, out provider) || provider.DeferredSource == null) continue;
                parseWatch.Start();
                try
                {
                    // A query-bearing module can require a helper-only chunk with no DAX header of its own.
                    string source = provider.DeferredSource;
                    provider.DeferredSource = null;
                    bool wasFiltered = !provider.Catalog.BindingsDeferred;
                    provider.Catalog = FaParser.Parse(source, true);
                    if (wasFiltered) filteredAssets--;
                    importPending.Enqueue(provider);
                }
                catch (Exception ex)
                {
                    failedAssets++;
                    warnings.Add("imported helper '" + provider.Uri.GetLeftPart(UriPartial.Path) + "' could not be inspected: " + ex.Message);
                }
                finally { parseWatch.Stop(); }
            }
        }
        Stopwatch linkWatch = Stopwatch.StartNew();
        try { FaImportLinker.Link(assets); }
        catch (Exception ex) { warnings.Add("imported templates could not be linked across script files: " + ex.Message); }
        linkWatch.Stop();
        JArray assetJson = new JArray();
        JArray modelJson = new JArray();
        foreach (FaAsset asset in assets)
        {
            foreach (FaModelMapping mapping in asset.Catalog.ModelMappings)
            {
                JObject model = new JObject();
                model["connectionAlias"] = mapping.Alias;
                model["sourcePath"] = asset.Path;
                model["modelWorkspaceId"] = mapping.WorkspaceId;
                model["modelId"] = mapping.ModelId;
                modelJson.Add(model);
            }
            JObject json = new JObject();
            json["uri"] = asset.Uri.AbsoluteUri;
            json["path"] = asset.Path;
            JArray queryJson = new JArray();
            foreach (FaQuery query in asset.Catalog.Queries) queryJson.Add(QueryJson(query));
            json["queries"] = queryJson;
            JObject constants = new JObject();
            foreach (KeyValuePair<string, string> constant in asset.Catalog.Constants) constants[constant.Key] = constant.Value;
            json["constants"] = constants;
            json["fieldCatalog"] = new JArray(asset.Catalog.FieldCatalog.ToArray());
            JArray aliasJson = new JArray();
            foreach (string[] pair in asset.Catalog.ColumnAliases)
            {
                JObject alias = new JObject();
                alias["fromTable"] = pair[0]; alias["fromName"] = pair[1]; alias["toTable"] = pair[2]; alias["toName"] = pair[3];
                aliasJson.Add(alias);
            }
            json["columnAliases"] = aliasJson;
            assetJson.Add(json);
        }
        result["eligibleAssets"] = files.Count;
        result["unvisitedAssets"] = pending.Count;
        result["assetCount"] = assetCount;
        result["failedAssets"] = failedAssets;
        result["filteredAssets"] = filteredAssets;
        result["assetLimitReached"] = pending.Count > 0;
        result["scriptChars"] = scriptChars;
        result["readSeconds"] = readWatch.Elapsed.TotalSeconds;
        result["parseSeconds"] = parseWatch.Elapsed.TotalSeconds;
        result["linkSeconds"] = linkWatch.Elapsed.TotalSeconds;
        result["warnings"] = new JArray(warnings.ToArray());
        result["messages"] = new JArray(messages.ToArray());
        result["assets"] = assetJson;
        result["modelMappings"] = modelJson;
    }
}

FabricAppExtractor.Run();

