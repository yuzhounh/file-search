namespace FileSearch.Core;

internal static class NameQuery
{
    internal sealed record Compiled(string EverythingTerm, Func<string, bool> Matches);

    public static Compiled Compile(string query) => new Parser(query).Parse();

    private enum Kind { End, Text, And, Or, Not, Open, Close }

    private sealed class Parser(string query)
    {
        private int position;
        private Kind kind;
        private string value = "";

        public Compiled Parse()
        {
            Read();
            if (kind == Kind.End) return new("", _ => true);
            var expression = ParseOr(0);
            if (kind != Kind.End) throw new FormatException("括号未配对。");
            return expression;
        }

        private Compiled ParseOr(int depth)
        {
            var terms = new List<Compiled> { ParseAnd(depth) };
            while (kind == Kind.Or)
            {
                Read();
                terms.Add(ParseAnd(depth));
            }
            return Group(terms, any: true);
        }

        private Compiled ParseAnd(int depth)
        {
            var terms = new List<Compiled> { ParseOperand(depth) };
            while (kind is Kind.And or Kind.Not or Kind.Open or Kind.Text)
            {
                if (kind == Kind.And) Read();
                terms.Add(ParseOperand(depth));
            }
            return Group(terms, any: false);
        }

        private Compiled ParseOperand(int depth)
        {
            var negate = false;
            while (kind == Kind.Not)
            {
                negate = !negate;
                Read();
            }

            Compiled term;
            if (kind == Kind.Open)
            {
                if (depth == 64) throw new FormatException("括号嵌套过深。");
                Read();
                term = ParseOr(depth + 1);
                if (kind != Kind.Close) throw new FormatException("缺少右括号。");
            }
            else if (kind == Kind.Text)
            {
                var literal = value;
                term = new(EverythingSearch.Literal(literal), name => name.Contains(literal, StringComparison.OrdinalIgnoreCase));
            }
            else
                throw new FormatException("此处需要关键词或括号分组。");

            Read();
            return negate ? new("<!" + term.EverythingTerm + ">", name => !term.Matches(name)) : term;
        }

        // Group each compound expression to enforce File Search's precedence in Everything.
        private static Compiled Group(List<Compiled> terms, bool any)
        {
            if (terms.Count == 1) return terms[0];
            var expression = "<" + string.Join(any ? "|" : " ", terms.Select(term => term.EverythingTerm)) + ">";
            return new(expression, any ? name => terms.Any(term => term.Matches(name)) : name => terms.All(term => term.Matches(name)));
        }

        private void Read()
        {
            while (position < query.Length && char.IsWhiteSpace(query[position])) position++;
            if (position == query.Length) { kind = Kind.End; return; }

            var start = position++;
            switch (query[start])
            {
                case '(':
                    kind = Kind.Open;
                    return;
                case ')':
                    kind = Kind.Close;
                    return;
                case '"':
                    var end = query.IndexOf('"', position);
                    if (end < 0) throw new FormatException("缺少结束双引号。");
                    if (end == position) throw new FormatException("双引号内需要输入文字。");
                    value = query[position..end];
                    position = end + 1;
                    kind = Kind.Text;
                    return;
            }

            while (position < query.Length && !char.IsWhiteSpace(query[position]) && query[position] is not ('(' or ')' or '"'))
                position++;
            value = query[start..position];
            kind = value switch { "AND" => Kind.And, "OR" => Kind.Or, "NOT" => Kind.Not, _ => Kind.Text };
        }
    }
}
