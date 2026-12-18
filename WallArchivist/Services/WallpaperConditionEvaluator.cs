using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace WallArchivist.Services;

/// <summary>
/// Evaluates Wallpaper Engine project.json property "condition" expressions using a
/// cached, allocation-free AST with value-type EvalValue (no per-eval tokenizing or boxing).
/// </summary>
internal static class WallpaperConditionEvaluator
{
    private const int MaxCompiledCacheEntries = 1024;
    private static readonly ConcurrentDictionary<string, Expr> CompiledCache = new(StringComparer.Ordinal);

    public static bool Evaluate(string? condition, IReadOnlyDictionary<string, JsonNode?> values)
    {
        if (string.IsNullOrWhiteSpace(condition)) return true;
        try
        {
            if (!CompiledCache.TryGetValue(condition, out var expr))
            {
                if (CompiledCache.Count >= MaxCompiledCacheEntries)
                    CompiledCache.Clear();
                expr = CompiledCache.GetOrAdd(condition, Compile);
            }
            return expr.Eval(values).IsTruthy();
        }
        catch
        {
            // Never hide a property on an unknown or malformed author condition
            return true;
        }
    }

    internal static string NodeToKeyString(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
            if (v.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
        }
        return node.ToJsonString();
    }

    private enum ValKind : byte { Null, Bool, Number, String }

    private readonly struct EvalValue
    {
        public readonly ValKind Kind;
        public readonly bool BoolVal;
        public readonly double NumVal;
        public readonly string? StrVal;

        public static readonly EvalValue Null = default;
        public static EvalValue FromBool(bool b) => new(ValKind.Bool, b, b ? 1 : 0, null);
        public static EvalValue FromNumber(double d) => new(ValKind.Number, false, d, null);
        public static EvalValue FromString(string s) => new(ValKind.String, false, 0, s);

        private EvalValue(ValKind kind, bool b, double d, string? s)
        {
            Kind = kind;
            BoolVal = b;
            NumVal = d;
            StrVal = s;
        }

        public bool IsTruthy() => Kind switch
        {
            ValKind.Null => false,
            ValKind.Bool => BoolVal,
            ValKind.Number => Math.Abs(NumVal) > 1e-12 && !double.IsNaN(NumVal),
            ValKind.String => StrVal is { Length: > 0 } s
                && !s.Equals("false", StringComparison.OrdinalIgnoreCase)
                && s != "0",
            _ => false
        };

        public bool TryAsNumber(out double number)
        {
            switch (Kind)
            {
                case ValKind.Number:
                    number = NumVal;
                    return true;
                case ValKind.Bool:
                    number = BoolVal ? 1 : 0;
                    return true;
                case ValKind.String when StrVal is not null
                    && double.TryParse(StrVal.AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed):
                    number = parsed;
                    return true;
                default:
                    number = 0;
                    return false;
            }
        }

        public string AsComparableString() => Kind switch
        {
            ValKind.Bool => BoolVal ? "true" : "false",
            ValKind.Number => NumVal.ToString(CultureInfo.InvariantCulture),
            ValKind.String => StrVal ?? "",
            _ => ""
        };

        public static bool LooseEquals(in EvalValue a, in EvalValue b)
        {
            if (a.Kind == ValKind.Null && b.Kind == ValKind.Null) return true;
            if (a.Kind == ValKind.Null || b.Kind == ValKind.Null) return false;
            if (a.Kind == ValKind.Bool && b.Kind == ValKind.Bool) return a.BoolVal == b.BoolVal;
            if (a.TryAsNumber(out double da) && b.TryAsNumber(out double db))
                return Math.Abs(da - db) < 1e-9;
            return string.Equals(a.AsComparableString(), b.AsComparableString(), StringComparison.OrdinalIgnoreCase);
        }

        public static int CompareNumbers(in EvalValue a, in EvalValue b)
        {
            double da = a.TryAsNumber(out double x) ? x : 0;
            double db = b.TryAsNumber(out double y) ? y : 0;
            return da.CompareTo(db);
        }
    }

    private abstract class Expr
    {
        public abstract EvalValue Eval(IReadOnlyDictionary<string, JsonNode?> values);
    }

    private sealed class ConstExpr(EvalValue val) : Expr
    {
        public static readonly ConstExpr True = new(EvalValue.FromBool(true));
        public static readonly ConstExpr False = new(EvalValue.FromBool(false));
        public static readonly ConstExpr Null = new(EvalValue.Null);
        public override EvalValue Eval(IReadOnlyDictionary<string, JsonNode?> values) => val;
    }

    private sealed class PropExpr(string key, bool lengthOnly) : Expr
    {
        public override EvalValue Eval(IReadOnlyDictionary<string, JsonNode?> values)
        {
            if (!values.TryGetValue(key, out var node) || node is null)
                return lengthOnly ? EvalValue.FromNumber(0) : EvalValue.Null;

            if (node is JsonValue v)
            {
                switch (v.GetValueKind())
                {
                    case System.Text.Json.JsonValueKind.True:
                        return lengthOnly ? EvalValue.FromNumber(0) : EvalValue.FromBool(true);
                    case System.Text.Json.JsonValueKind.False:
                        return lengthOnly ? EvalValue.FromNumber(0) : EvalValue.FromBool(false);
                    case System.Text.Json.JsonValueKind.Number:
                        if (lengthOnly) return EvalValue.FromNumber(0);
                        if (v.TryGetValue<int>(out int i)) return EvalValue.FromNumber(i);
                        if (v.TryGetValue<long>(out long l)) return EvalValue.FromNumber(l);
                        if (v.TryGetValue<double>(out double d)) return EvalValue.FromNumber(d);
                        if (v.TryGetValue<decimal>(out decimal m)) return EvalValue.FromNumber((double)m);
                        break;
                    case System.Text.Json.JsonValueKind.String:
                        if (v.TryGetValue<string>(out var s))
                            return lengthOnly ? EvalValue.FromNumber(s.Length) : EvalValue.FromString(s);
                        break;
                    case System.Text.Json.JsonValueKind.Null:
                        return lengthOnly ? EvalValue.FromNumber(0) : EvalValue.Null;
                }
            }
            string raw = node.ToJsonString();
            return lengthOnly ? EvalValue.FromNumber(raw.Length) : EvalValue.FromString(raw);
        }
    }

    private sealed class NotExpr(Expr inner) : Expr
    {
        public override EvalValue Eval(IReadOnlyDictionary<string, JsonNode?> values) =>
            EvalValue.FromBool(!inner.Eval(values).IsTruthy());
    }

    private enum BinOp : byte { Or, And, Eq, Neq, Lt, Lte, Gt, Gte }

    private sealed class BinaryExpr(BinOp op, Expr left, Expr right) : Expr
    {
        public override EvalValue Eval(IReadOnlyDictionary<string, JsonNode?> values)
        {
            if (op == BinOp.Or)
                return EvalValue.FromBool(left.Eval(values).IsTruthy() || right.Eval(values).IsTruthy());
            if (op == BinOp.And)
                return EvalValue.FromBool(left.Eval(values).IsTruthy() && right.Eval(values).IsTruthy());

            var l = left.Eval(values);
            var r = right.Eval(values);
            return EvalValue.FromBool(op switch
            {
                BinOp.Eq => EvalValue.LooseEquals(l, r),
                BinOp.Neq => !EvalValue.LooseEquals(l, r),
                BinOp.Lt => EvalValue.CompareNumbers(l, r) < 0,
                BinOp.Lte => EvalValue.CompareNumbers(l, r) <= 0,
                BinOp.Gt => EvalValue.CompareNumbers(l, r) > 0,
                BinOp.Gte => EvalValue.CompareNumbers(l, r) >= 0,
                _ => false
            });
        }
    }

    private sealed class IncludesExpr(Expr[] items, Expr target) : Expr
    {
        public override EvalValue Eval(IReadOnlyDictionary<string, JsonNode?> values)
        {
            var t = target.Eval(values);
            for (int i = 0; i < items.Length; i++)
            {
                if (EvalValue.LooseEquals(items[i].Eval(values), t))
                    return EvalValue.FromBool(true);
            }
            return EvalValue.FromBool(false);
        }
    }

    private enum TokenKind : byte
    {
        Ident, Number, String, True, False, Null,
        LParen, RParen, LBracket, RBracket, Comma, Dot,
        And, Or, Not, Eq, Neq, Lt, Lte, Gt, Gte, Eof
    }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static Expr Compile(string condition)
    {
        var tokens = Tokenize(condition);
        if (tokens.Count <= 1) return ConstExpr.True;
        var parser = new Parser(tokens);
        return parser.ParseOr();
    }

    private static List<Token> Tokenize(string input)
    {
        var list = new List<Token>(12);
        int i = 0;
        while (i < input.Length)
        {
            char c = input[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            switch (c)
            {
                case '(': list.Add(new(TokenKind.LParen, "(")); i++; continue;
                case ')': list.Add(new(TokenKind.RParen, ")")); i++; continue;
                case '[': list.Add(new(TokenKind.LBracket, "[")); i++; continue;
                case ']': list.Add(new(TokenKind.RBracket, "]")); i++; continue;
                case ',': list.Add(new(TokenKind.Comma, ",")); i++; continue;
                case '.': list.Add(new(TokenKind.Dot, ".")); i++; continue;
            }
            if (c == '&' && i + 1 < input.Length && input[i + 1] == '&') { list.Add(new(TokenKind.And, "&&")); i += 2; continue; }
            if (c == '|' && i + 1 < input.Length && input[i + 1] == '|') { list.Add(new(TokenKind.Or, "||")); i += 2; continue; }
            if (c == '=' && i + 1 < input.Length && input[i + 1] == '=')
            {
                i += (i + 2 < input.Length && input[i + 2] == '=') ? 3 : 2;
                list.Add(new(TokenKind.Eq, "=="));
                continue;
            }
            if (c == '!' && i + 1 < input.Length && input[i + 1] == '=')
            {
                i += (i + 2 < input.Length && input[i + 2] == '=') ? 3 : 2;
                list.Add(new(TokenKind.Neq, "!="));
                continue;
            }
            if (c == '!') { list.Add(new(TokenKind.Not, "!")); i++; continue; }
            if (c == '<')
            {
                if (i + 1 < input.Length && input[i + 1] == '=') { list.Add(new(TokenKind.Lte, "<=")); i += 2; }
                else { list.Add(new(TokenKind.Lt, "<")); i++; }
                continue;
            }
            if (c == '>')
            {
                if (i + 1 < input.Length && input[i + 1] == '=') { list.Add(new(TokenKind.Gte, ">=")); i += 2; }
                else { list.Add(new(TokenKind.Gt, ">")); i++; }
                continue;
            }
            if (c is '\'' or '"')
            {
                char quote = c;
                i++;
                var sb = new StringBuilder();
                while (i < input.Length && input[i] != quote)
                {
                    if (input[i] == '\\' && i + 1 < input.Length) { i++; sb.Append(input[i++]); }
                    else sb.Append(input[i++]);
                }
                if (i < input.Length) i++;
                list.Add(new(TokenKind.String, sb.ToString()));
                continue;
            }
            if (char.IsDigit(c) || (c == '-' && i + 1 < input.Length && char.IsDigit(input[i + 1])))
            {
                int start = i++;
                while (i < input.Length && (char.IsDigit(input[i]) || input[i] == '.')) i++;
                list.Add(new(TokenKind.Number, input[start..i]));
                continue;
            }
            if (char.IsLetter(c) || c is '_' or '$')
            {
                int start = i++;
                while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] is '_' or '$')) i++;
                string ident = input[start..i];
                list.Add(ident switch
                {
                    "true" => new(TokenKind.True, ident),
                    "false" => new(TokenKind.False, ident),
                    "null" or "undefined" => new(TokenKind.Null, ident),
                    _ => new(TokenKind.Ident, ident)
                });
                continue;
            }
            i++;
        }
        list.Add(new(TokenKind.Eof, ""));
        return list;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _pos;
        private Token Current => _pos < tokens.Count ? tokens[_pos] : new(TokenKind.Eof, "");

        private bool Match(TokenKind kind)
        {
            if (Current.Kind != kind) return false;
            _pos++;
            return true;
        }

        public Expr ParseOr()
        {
            var left = ParseAnd();
            while (Match(TokenKind.Or)) left = new BinaryExpr(BinOp.Or, left, ParseAnd());
            return left;
        }

        private Expr ParseAnd()
        {
            var left = ParseComparison();
            while (Match(TokenKind.And)) left = new BinaryExpr(BinOp.And, left, ParseComparison());
            return left;
        }

        private Expr ParseComparison()
        {
            var left = ParseUnary();
            while (Current.Kind is TokenKind.Eq or TokenKind.Neq or TokenKind.Lt or TokenKind.Lte or TokenKind.Gt or TokenKind.Gte)
            {
                BinOp op = Current.Kind switch
                {
                    TokenKind.Eq => BinOp.Eq,
                    TokenKind.Neq => BinOp.Neq,
                    TokenKind.Lt => BinOp.Lt,
                    TokenKind.Lte => BinOp.Lte,
                    TokenKind.Gt => BinOp.Gt,
                    _ => BinOp.Gte
                };
                _pos++;
                left = new BinaryExpr(op, left, ParseUnary());
            }
            return left;
        }

        private Expr ParseUnary() => Match(TokenKind.Not) ? new NotExpr(ParseUnary()) : ParsePrimary();

        private Expr ParsePrimary()
        {
            if (Match(TokenKind.LParen))
            {
                var inner = ParseOr();
                Match(TokenKind.RParen);
                return inner;
            }

            if (Match(TokenKind.LBracket))
            {
                var items = new List<Expr>();
                if (Current.Kind != TokenKind.RBracket)
                {
                    items.Add(ParseOr());
                    while (Match(TokenKind.Comma))
                    {
                        if (Current.Kind == TokenKind.RBracket) break;
                        items.Add(ParseOr());
                    }
                }
                Match(TokenKind.RBracket);

                if (Match(TokenKind.Dot) && Current.Kind == TokenKind.Ident && Current.Text.Equals("includes", StringComparison.OrdinalIgnoreCase))
                {
                    _pos++;
                    if (Match(TokenKind.LParen))
                    {
                        var target = ParseOr();
                        Match(TokenKind.RParen);
                        return new IncludesExpr(items.ToArray(), target);
                    }
                }
                return ConstExpr.True;
            }

            var tok = Current;
            switch (tok.Kind)
            {
                case TokenKind.True: _pos++; return ConstExpr.True;
                case TokenKind.False: _pos++; return ConstExpr.False;
                case TokenKind.Null: _pos++; return ConstExpr.Null;
                case TokenKind.Number:
                    _pos++;
                    double d = double.TryParse(tok.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 0d;
                    return new ConstExpr(EvalValue.FromNumber(d));
                case TokenKind.String:
                    _pos++;
                    return new ConstExpr(EvalValue.FromString(tok.Text));
                case TokenKind.Ident:
                    _pos++;
                    string propName = tok.Text;
                    bool lengthOnly = false;
                    if (Match(TokenKind.Dot) && Current.Kind == TokenKind.Ident)
                    {
                        lengthOnly = Current.Text.Equals("length", StringComparison.OrdinalIgnoreCase);
                        _pos++;
                    }
                    if (Match(TokenKind.LParen))
                    {
                        while (Current.Kind is not (TokenKind.RParen or TokenKind.Eof)) _pos++;
                        Match(TokenKind.RParen);
                        return ConstExpr.True;
                    }
                    return new PropExpr(propName, lengthOnly);
                default:
                    _pos++;
                    return ConstExpr.Null;
            }
        }
    }
}
