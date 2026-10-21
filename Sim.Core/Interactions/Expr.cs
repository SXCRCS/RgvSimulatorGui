using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Kean.Tools.RgvSimulatorGui.Interactions
{
    /// <summary>
    /// 规则里的条件表达式（设计文档第 7.2 节）：引用（a.b.c）、字面量（数字、true/false、null、'文字'）、
    /// == != &gt; &gt;= &lt; &lt;=、&amp;&amp; || !、括号、5 个关系函数。不支持变量、循环、算术。
    /// call 步骤里的 "设备.操作(参数)" 也用这个解析器（MethodCall 只允许出现在 call 步骤）。
    /// </summary>
    internal abstract class Expr
    {
        public abstract object Eval(IExprContext context);

        /// <summary>原文（报错、追踪用）</summary>
        public string Text { get; set; }

        public virtual IEnumerable<Expr> Children => Enumerable.Empty<Expr>();

        public IEnumerable<Expr> Walk() => new[] { this }.Concat(Children.SelectMany(c => c.Walk()));

        public static Expr Parse(string text) => new Parser(text).ParseAll();

        // ===== 求值时的值比较 =====

        public static bool Truthy(object value) => value switch
        {
            null => false,
            bool b => b,
            long l => l != 0,
            int i => i != 0,
            double d => d != 0,
            string s => s.Length > 0,
            _ => true
        };

        public static bool Same(object a, object b)
        {
            if (a == null || b == null)
            {
                return a == null && b == null;
            }
            if (ToNumber(a) is double x && ToNumber(b) is double y)
            {
                return x == y;
            }
            return a.Equals(b);
        }

        public static double? ToNumber(object value) => value switch
        {
            long l => l,
            int i => i,
            double d => d,
            ushort u => u,
            byte b => b,
            DeviceRef d => d.Id,
            _ => null
        };
    }

    /// <summary>求值环境：根名字（self、cell、with 起的名字）、成员、关系函数</summary>
    internal interface IExprContext
    {
        object Root(string name);

        object Member(object target, string name);

        object Call(string function, object[] args);
    }

    internal sealed class Literal(object value) : Expr
    {
        public object Value { get; } = value;

        public override object Eval(IExprContext context) => Value;
    }

    internal sealed class RootRef(string name) : Expr
    {
        public string Name { get; } = name;

        public override object Eval(IExprContext context) => context.Root(Name);
    }

    internal sealed class MemberRef(Expr target, string name) : Expr
    {
        public Expr Target { get; } = target;
        public string Name { get; } = name;

        public override IEnumerable<Expr> Children => new[] { Target };

        // yzc 引用链上有 null 就得 null（如 deviceAt(cell).kind 在格子没有设备时为 null），不报错
        public override object Eval(IExprContext context) => Target.Eval(context) is { } value ? context.Member(value, Name) : null;
    }

    internal sealed class FunctionCall(string name, IReadOnlyList<Expr> args) : Expr
    {
        public string Name { get; } = name;
        public IReadOnlyList<Expr> Args { get; } = args;

        public override IEnumerable<Expr> Children => Args;

        public override object Eval(IExprContext context) => context.Call(Name, Args.Select(a => a.Eval(context)).ToArray());
    }

    /// <summary>设备.操作(参数)：只在 call 步骤里用，表达式求值时不允许</summary>
    internal sealed class MethodCall(Expr target, string name, IReadOnlyList<Expr> args) : Expr
    {
        public Expr Target { get; } = target;
        public string Name { get; } = name;
        public IReadOnlyList<Expr> Args { get; } = args;

        public override IEnumerable<Expr> Children => new[] { Target }.Concat(Args);

        public override object Eval(IExprContext context) => throw new InvalidOperationException($"{Text}：条件里不能调用操作");
    }

    internal sealed class Unary(string op, Expr operand) : Expr
    {
        public string Op { get; } = op;
        public Expr Operand { get; } = operand;

        public override IEnumerable<Expr> Children => new[] { Operand };

        public override object Eval(IExprContext context) => !Truthy(Operand.Eval(context));
    }

    internal sealed class Binary(string op, Expr left, Expr right) : Expr
    {
        public string Op { get; } = op;
        public Expr Left { get; } = left;
        public Expr Right { get; } = right;

        public override IEnumerable<Expr> Children => new[] { Left, Right };

        public override object Eval(IExprContext context)
        {
            switch (Op)
            {
                case "&&":
                    return Truthy(Left.Eval(context)) && Truthy(Right.Eval(context));
                case "||":
                    return Truthy(Left.Eval(context)) || Truthy(Right.Eval(context));
            }
            object a = Left.Eval(context), b = Right.Eval(context);
            switch (Op)
            {
                case "==": return Same(a, b);
                case "!=": return !Same(a, b);
            }
            // yzc 大小比较只比数字，有一边不是数字（含 null）就不成立
            if (ToNumber(a) is not double x || ToNumber(b) is not double y)
            {
                return false;
            }
            return Op switch
            {
                ">" => x > y,
                ">=" => x >= y,
                "<" => x < y,
                "<=" => x <= y,
                _ => throw new InvalidOperationException($"不认识的运算符 {Op}")
            };
        }
    }

    internal sealed class ExprException(string message) : Exception(message);

    /// <summary>递归下降：or → and → not → compare → postfix → primary</summary>
    internal sealed class Parser
    {
        private readonly string _text;
        private readonly List<(string Kind, string Value, int At)> _tokens = new();
        private int _pos;

        public Parser(string text)
        {
            _text = text ?? "";
            Tokenize();
        }

        public Expr ParseAll()
        {
            if (_tokens.Count == 0)
            {
                throw new ExprException("表达式是空的");
            }
            var expr = Or();
            if (_pos < _tokens.Count)
            {
                throw new ExprException($"「{_text}」第 {_tokens[_pos].At + 1} 个字符附近多出「{_tokens[_pos].Value}」");
            }
            return expr;
        }

        private void Tokenize()
        {
            int i = 0;
            while (i < _text.Length)
            {
                char c = _text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }
                int start = i;
                if (char.IsDigit(c))
                {
                    while (i < _text.Length && (char.IsDigit(_text[i]) || _text[i] == '.'))
                    {
                        i++;
                    }
                    _tokens.Add(("num", _text[start..i], start));
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    while (i < _text.Length && (char.IsLetterOrDigit(_text[i]) || _text[i] == '_'))
                    {
                        i++;
                    }
                    _tokens.Add(("id", _text[start..i], start));
                    continue;
                }
                if (c == '\'')
                {
                    var sb = new StringBuilder();
                    i++;
                    while (i < _text.Length && _text[i] != '\'')
                    {
                        sb.Append(_text[i++]);
                    }
                    if (i >= _text.Length)
                    {
                        throw new ExprException($"「{_text}」里的文字少了右引号");
                    }
                    i++;
                    _tokens.Add(("str", sb.ToString(), start));
                    continue;
                }
                string two = i + 1 < _text.Length ? _text.Substring(i, 2) : null;
                if (two is "==" or "!=" or ">=" or "<=" or "&&" or "||")
                {
                    _tokens.Add(("op", two, start));
                    i += 2;
                    continue;
                }
                if ("<>!().,".IndexOf(c) >= 0)
                {
                    _tokens.Add(("op", c.ToString(), start));
                    i++;
                    continue;
                }
                throw new ExprException($"「{_text}」第 {i + 1} 个字符「{c}」不认识（不支持算术、赋值）");
            }
        }

        private bool Is(string value) => _pos < _tokens.Count && _tokens[_pos].Kind != "str" && _tokens[_pos].Value == value;

        private void Expect(string value)
        {
            if (!Is(value))
            {
                throw new ExprException($"「{_text}」缺少「{value}」");
            }
            _pos++;
        }

        private Expr Or()
        {
            var left = And();
            while (Is("||"))
            {
                _pos++;
                left = Mark(new Binary("||", left, And()));
            }
            return left;
        }

        private Expr And()
        {
            var left = Not();
            while (Is("&&"))
            {
                _pos++;
                left = Mark(new Binary("&&", left, Not()));
            }
            return left;
        }

        private Expr Not()
        {
            if (Is("!"))
            {
                _pos++;
                return Mark(new Unary("!", Not()));
            }
            return Compare();
        }

        private Expr Compare()
        {
            var left = Postfix();
            foreach (var op in new[] { "==", "!=", ">=", "<=", ">", "<" })
            {
                if (Is(op))
                {
                    _pos++;
                    return Mark(new Binary(op, left, Postfix()));
                }
            }
            return left;
        }

        private Expr Postfix()
        {
            var expr = Primary();
            while (Is("."))
            {
                _pos++;
                if (_pos >= _tokens.Count || _tokens[_pos].Kind != "id")
                {
                    throw new ExprException($"「{_text}」的「.」后面要跟名字");
                }
                string name = _tokens[_pos++].Value;
                expr = Is("(") ? Mark(new MethodCall(expr, name, Args())) : Mark(new MemberRef(expr, name));
            }
            return expr;
        }

        private List<Expr> Args()
        {
            Expect("(");
            var args = new List<Expr>();
            if (!Is(")"))
            {
                args.Add(Or());
                while (Is(","))
                {
                    _pos++;
                    args.Add(Or());
                }
            }
            Expect(")");
            return args;
        }

        private Expr Primary()
        {
            if (_pos >= _tokens.Count)
            {
                throw new ExprException($"「{_text}」没写完");
            }
            var (kind, value, _) = _tokens[_pos];
            if (kind == "op" && value == "(")
            {
                _pos++;
                var inner = Or();
                Expect(")");
                return inner;
            }
            _pos++;
            switch (kind)
            {
                case "num":
                    return Mark(value.Contains('.')
                        ? new Literal(double.Parse(value, CultureInfo.InvariantCulture))
                        : new Literal(long.Parse(value, CultureInfo.InvariantCulture)));
                case "str":
                    return Mark(new Literal(value));
                case "id":
                    switch (value)
                    {
                        case "true": return Mark(new Literal(true));
                        case "false": return Mark(new Literal(false));
                        case "null": return Mark(new Literal(null));
                    }
                    return Is("(") ? Mark(new FunctionCall(value, Args())) : Mark(new RootRef(value));
            }
            throw new ExprException($"「{_text}」里「{value}」放错了位置");
        }

        private Expr Mark(Expr expr)
        {
            expr.Text = _text;
            return expr;
        }
    }
}
