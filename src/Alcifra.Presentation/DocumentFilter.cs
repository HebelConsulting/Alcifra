using System.Globalization;
using System.Text;

namespace Alcifra.Presentation;

/// <summary>What a document filter can test, shared by the archive's selection and the search tab (#2633/#2674).</summary>
public enum DocumentFilterField
{
    /// <summary>When the document was filed — <c>Document.CreatedAt</c> (the export's "FilingDate").</summary>
    FilingDate,

    /// <summary>The document's own date (and optionally time).</summary>
    DocumentDate,

    /// <summary>When the current document VERSION was created.</summary>
    VersionDate,

    /// <summary>Who filed the document (a user or service account name).</summary>
    CreatedBy,

    /// <summary>Who created the current version.</summary>
    VersionCreatedBy,

    /// <summary>The assigned mask, by name.</summary>
    Mask,

    /// <summary>One of the mask's EAV index fields, by field name — <see cref="DocumentFilterCondition.FieldName"/>.</summary>
    IndexField,

    /// <summary>The document's name, matched as a case-insensitive glob (<c>*</c>, <c>?</c>).</summary>
    Name,

    /// <summary>The sensitivity label, by name.</summary>
    SensitivityLabel,

    /// <summary>The sensitivity label's rank is at least the value (numeric).</summary>
    SensitivityRank,

    /// <summary>
    /// The document's number of CONFIRMED versions (numeric) — the same count the Versions dialog shows, so
    /// <c>versionCount &gt; 1 and versionCount &lt; 5</c> reads "revised, but fewer than five times".
    /// </summary>
    VersionCount,

    /// <summary>
    /// The CURRENT version's file size (numeric, bytes) — the listing row's own number (the pinned
    /// <c>CurrentVersionId</c>, else the latest confirmed version), written with an optional 1024-based unit:
    /// <c>versionFileSize &gt; 10 MB</c> (#2706).
    /// </summary>
    VersionFileSize,

    /// <summary>The document's CURRENT workflow state, by name.</summary>
    WorkflowState,
}

/// <summary>How a condition compares, translated per engine (EF today; OpenSearch in #2674).</summary>
public enum DocumentFilterOperator
{
    Equal,
    NotEqual,
    GreaterThan,
    GreaterOrEqual,
    LessThan,
    LessOrEqual,

    /// <summary>Case-insensitive substring/glob containment — the <c>~</c> operator.</summary>
    Contains,

    /// <summary>Membership in a listed set — <c>in (a, b, c)</c>.</summary>
    In,
}

/// <summary>
/// One test: a field, how to compare, and the values. <paramref name="FieldName"/> names the EAV field for
/// <see cref="DocumentFilterField.IndexField"/> and is null otherwise.
/// </summary>
public sealed record DocumentFilterCondition(
    DocumentFilterField Field, DocumentFilterOperator Operator, IReadOnlyList<string> Values, string? FieldName = null);

/// <summary>
/// A document filter as a TREE (owner decision 2026-12-08, #2633/#2674): conditions joined by ALL (AND) or ANY (OR),
/// nestable, so priority is expressed by grouping rather than by operator precedence. The SAME model serves the
/// archive's selection and the search tab; the archive applies it as a refinement INSIDE the ticked subtrees — the
/// folder skeleton always travels — and the search tab as its query filter.
/// </summary>
public abstract record DocumentFilterNode;

/// <summary>AND: every child must match.</summary>
public sealed record DocumentFilterAll(IReadOnlyList<DocumentFilterNode> Children) : DocumentFilterNode;

/// <summary>OR: at least one child must match.</summary>
public sealed record DocumentFilterAny(IReadOnlyList<DocumentFilterNode> Children) : DocumentFilterNode;

/// <summary>A leaf: one condition.</summary>
public sealed record DocumentFilterTest(DocumentFilterCondition Condition) : DocumentFilterNode;

/// <summary>
/// The one text form of a document filter (#2633), the canonical serialisation everywhere it leaves a surface: the
/// wire parameter, the CLI argument, a saved filter's field, and the archive cover's recorded description (rendered,
/// not re-parsed). One grammar, one parser — the UIs build the typed model and render it with
/// <see cref="DocumentFilterText.Format"/>, and the server parses it back with <see cref="DocumentFilterText.TryParse"/>
/// into the same model. Nothing concatenates an engine's query language (ADR 1114).
/// </summary>
/// <remarks>
/// <para>
/// Grammar: <c>expr := term (OR term)*</c>; <c>term := test (AND test)*</c>; <c>test := '(' expr ')' | condition</c>;
/// <c>condition := field ['.' name] operator value | field '.' name 'in' '(' value (',' value)* ')'</c>. Operators:
/// <c>=</c>, <c>!=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>~</c> (containment/glob), <c>in</c>.
/// Values are quoted with double quotes when they contain spaces, parentheses, commas or the word AND/OR; a quoted
/// value escapes <c>"</c> and <c>\</c> with a backslash. Field names are the enumerated members in camelCase
/// (<c>filingDate</c>, <c>documentDate</c>, <c>createdBy</c>, <c>mask</c>, <c>index.number</c>, <c>name</c>,
/// <c>sensitivityLabel</c>, <c>sensitivityRank</c>, <c>workflowState</c>).
/// </para>
/// <para>
/// <b>Depth is capped</b> (<see cref="MaxDepth"/>): the tree is evaluated in query engines whose nesting multiplies
/// clauses, so a crafted filter is refused by name rather than allowed to explode a query.
/// </para>
/// </remarks>
public static class DocumentFilterText
{
    /// <summary>The deepest nesting a parsed or constructed filter may have.</summary>
    public const int MaxDepth = 8;

    public static string Format(DocumentFilterNode node) => Render(node);

    public static bool TryParse(string text, out DocumentFilterNode filter, out string? problem) =>
        TryParse(text, out filter, out problem, out _);

    /// <summary>Parse, also answering the conditions in source order (the saved-filter editor's chips).</summary>
    public static bool TryParse(string text, out DocumentFilterNode filter, out string? problem, out IReadOnlyList<DocumentFilterCondition> conditions)
    {
        var parser = new Parser(Tokenize(text));
        filter = new DocumentFilterAll([]);
        conditions = [];
        if (parser.Failed is { } tokenProblem)
        {
            problem = tokenProblem;
            return false;
        }

        try
        {
            var node = parser.ParseExpression(0);
            if (!parser.AtEnd)
            {
                problem = $"Unexpected '{parser.Peek}'.";
                return false;
            }

            filter = node;
            conditions = parser.Conditions;
            problem = null;
            return true;
        }
        catch (FormatException e)
        {
            problem = e.Message;
            return false;
        }
    }

    private static string Render(DocumentFilterNode node) => node switch
    {
        DocumentFilterTest test => RenderCondition(test.Condition),
        DocumentFilterAny any => string.Join(" OR ", any.Children.Select(child => Wrap(child, " OR "))),
        DocumentFilterAll all => string.Join(" AND ", all.Children.Select(child => Wrap(child, " AND "))),
        _ => throw new ArgumentOutOfRangeException(nameof(node)),
    };

    // A child that joins with the same connective needs no parentheses; one that joins differently does.
    private static string Wrap(DocumentFilterNode child, string connective)
    {
        var rendered = Render(child);
        var needs = child switch
        {
            DocumentFilterAny => connective.Trim() != "OR",
            DocumentFilterAll => connective.Trim() != "AND",
            _ => false,
        };
        return needs ? $"({rendered})" : rendered;
    }

    private static string RenderCondition(DocumentFilterCondition condition)
    {
        var field = FieldName(condition.Field) + (condition.FieldName is { Length: > 0 } name ? $".{Quote(name)}" : string.Empty);
        var values = condition.Values.Select(Quote);
        return condition.Operator switch
        {
            DocumentFilterOperator.In => $"{field} in ({string.Join(", ", values)})",
            _ => $"{field} {OperatorText(condition.Operator)} {Quote(condition.Values[0])}",
        };
    }

    private static string FieldName(DocumentFilterField field) => field switch
    {
        DocumentFilterField.FilingDate => "filingDate",
        DocumentFilterField.DocumentDate => "documentDate",
        DocumentFilterField.VersionDate => "versionDate",
        DocumentFilterField.CreatedBy => "createdBy",
        DocumentFilterField.VersionCreatedBy => "versionCreatedBy",
        DocumentFilterField.Mask => "mask",
        DocumentFilterField.IndexField => "index",
        DocumentFilterField.Name => "name",
        DocumentFilterField.SensitivityLabel => "sensitivityLabel",
        DocumentFilterField.SensitivityRank => "sensitivityRank",
        DocumentFilterField.VersionCount => "versionCount",
        DocumentFilterField.VersionFileSize => "versionFileSize",
        DocumentFilterField.WorkflowState => "workflowState",
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static string OperatorText(DocumentFilterOperator op) => op switch
    {
        DocumentFilterOperator.Equal => "=",
        DocumentFilterOperator.NotEqual => "!=",
        DocumentFilterOperator.GreaterThan => ">",
        DocumentFilterOperator.GreaterOrEqual => ">=",
        DocumentFilterOperator.LessThan => "<",
        DocumentFilterOperator.LessOrEqual => "<=",
        DocumentFilterOperator.Contains => "~",
        DocumentFilterOperator.In => "in",
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(c => c is ' ' or '(' or ')' or ',' or '"' or '\\') && !IsKeyword(value)
            ? value
            : $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    private static bool IsKeyword(string value) =>
        string.Equals(value, "AND", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "OR", StringComparison.OrdinalIgnoreCase);

    private enum TokenKind
    {
        Word, Quoted, LeftParen, RightParen, Comma, Operator,
    }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            switch (c)
            {
                case '(':
                    tokens.Add(new Token(TokenKind.LeftParen, "("));
                    i++;
                    continue;
                case ')':
                    tokens.Add(new Token(TokenKind.RightParen, ")"));
                    i++;
                    continue;
                case ',':
                    tokens.Add(new Token(TokenKind.Comma, ","));
                    i++;
                    continue;
                case '"':
                    {
                        var value = new StringBuilder();
                        i++;
                        while (i < text.Length && text[i] != '"')
                        {
                            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\')
                            {
                                value.Append(text[i + 1]);
                                i += 2;
                                continue;
                            }

                            value.Append(text[i++]);
                        }

                        if (i >= text.Length)
                        {
                            tokens.Add(new Token(TokenKind.Quoted, "\u0000unterminated"));
                            return tokens;
                        }

                        i++;   // closing quote
                        tokens.Add(new Token(TokenKind.Quoted, value.ToString()));
                        continue;
                    }

                case '=' or '!' or '>' or '<' or '~':
                    {
                        var start = i;
                        i++;
                        if (i < text.Length && text[i] == '=' && text[start] is '!' or '>' or '<')
                        {
                            i++;
                        }

                        tokens.Add(new Token(TokenKind.Operator, text[start..i]));
                        continue;
                    }
            }

            var begin = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')' or ',' or '=' or '!' or '>' or '<' or '~' or '"'))
            {
                i++;
            }

            tokens.Add(new Token(TokenKind.Word, text[begin..i]));
        }

        return tokens;
    }

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private int _position;

        public Parser(List<Token> tokens)
        {
            _tokens = tokens;
            Failed = tokens.Any(t => t.Text == "\u0000unterminated") ? "Unterminated quoted value." : null;
        }

        public string? Failed { get; }

        public IReadOnlyList<DocumentFilterCondition> Conditions { get; private set; } = [];

        private List<DocumentFilterCondition> _conditions = [];

        public bool AtEnd => _position >= _tokens.Count;

        public string Peek => AtEnd ? "<end>" : _tokens[_position].Text;

        public DocumentFilterNode ParseExpression(int depth)
        {
            depth++;
            if (depth > MaxDepth)
            {
                throw new FormatException($"The filter nests deeper than {MaxDepth} levels.");
            }

            var children = new List<DocumentFilterNode> { ParseTerm(depth) };
            while (!AtEnd && IsWord("OR"))
            {
                _position++;
                children.Add(ParseTerm(depth));
            }

            return children.Count == 1 ? children[0] : new DocumentFilterAny(children);
        }

        private DocumentFilterNode ParseTerm(int depth)
        {
            var children = new List<DocumentFilterNode> { ParseTest(depth) };
            while (!AtEnd && IsWord("AND"))
            {
                _position++;
                children.Add(ParseTest(depth));
            }

            return children.Count == 1 ? children[0] : new DocumentFilterAll(children);
        }

        private DocumentFilterNode ParseTest(int depth)
        {
            if (!AtEnd && _tokens[_position].Kind == TokenKind.LeftParen)
            {
                _position++;
                var inner = ParseExpression(depth);
                if (AtEnd || _tokens[_position].Kind != TokenKind.RightParen)
                {
                    throw new FormatException("Expected ')'.");
                }

                _position++;
                return inner;
            }

            return new DocumentFilterTest(ParseCondition());
        }

        private DocumentFilterCondition ParseCondition()
        {
            var fieldToken = Next();
            // `index."Customer number"`: the quoted name is its own token, glued back onto the trailing dot.
            if (fieldToken.EndsWith('.') && !AtEnd && _tokens[_position].Kind == TokenKind.Quoted)
            {
                fieldToken += _tokens[_position++].Text;
            }

            var parts = fieldToken.Split('.', 2);
            var field = parts[0] switch
            {
                "filingDate" => DocumentFilterField.FilingDate,
                "documentDate" => DocumentFilterField.DocumentDate,
                "versionDate" => DocumentFilterField.VersionDate,
                "createdBy" => DocumentFilterField.CreatedBy,
                "versionCreatedBy" => DocumentFilterField.VersionCreatedBy,
                "mask" => DocumentFilterField.Mask,
                "index" => DocumentFilterField.IndexField,
                "name" => DocumentFilterField.Name,
                "sensitivityLabel" => DocumentFilterField.SensitivityLabel,
                "sensitivityRank" => DocumentFilterField.SensitivityRank,
                "versionCount" => DocumentFilterField.VersionCount,
                "versionFileSize" => DocumentFilterField.VersionFileSize,
                "workflowState" => DocumentFilterField.WorkflowState,
                _ => throw new FormatException($"Unknown filter field '{parts[0]}'. Known: filingDate, documentDate, versionDate, createdBy, versionCreatedBy, mask, index.<field>, name, sensitivityLabel, sensitivityRank, versionCount, versionFileSize, workflowState."),
            };

            var fieldName = parts.Length > 1 ? parts[1] : null;
            if (field == DocumentFilterField.IndexField && string.IsNullOrWhiteSpace(fieldName))
            {
                throw new FormatException("index needs a field name: index.<name>.");
            }

            if (field != DocumentFilterField.IndexField && fieldName is not null)
            {
                throw new FormatException($"'{parts[0]}' takes no field name.");
            }

            var opToken = Next();
            if (string.Equals(opToken, "in", StringComparison.OrdinalIgnoreCase))
            {
                Expect(TokenKind.LeftParen);
                var values = new List<string> { NextValue(field) };
                while (!AtEnd && _tokens[_position].Kind == TokenKind.Comma)
                {
                    _position++;
                    values.Add(NextValue(field));
                }

                Expect(TokenKind.RightParen);
                ValidateOp(field, DocumentFilterOperator.In, values.Count);
                foreach (var listed in values)
                {
                    ValidateValue(field, listed);
                }

                return Record(new DocumentFilterCondition(field, DocumentFilterOperator.In, values, fieldName));
            }

            var op = opToken switch
            {
                "=" => DocumentFilterOperator.Equal,
                "!=" => DocumentFilterOperator.NotEqual,
                ">" => DocumentFilterOperator.GreaterThan,
                ">=" => DocumentFilterOperator.GreaterOrEqual,
                "<" => DocumentFilterOperator.LessThan,
                "<=" => DocumentFilterOperator.LessOrEqual,
                "~" => DocumentFilterOperator.Contains,
                _ => throw new FormatException($"Expected an operator after '{parts[0]}', found '{opToken}'."),
            };

            var value = NextValue(field);
            ValidateOp(field, op, 1);
            ValidateValue(field, value);
            return Record(new DocumentFilterCondition(field, op, [value], fieldName));
        }

        private void ValidateOp(DocumentFilterField field, DocumentFilterOperator op, int valueCount)
        {
            var numeric = field is DocumentFilterField.SensitivityRank or DocumentFilterField.VersionCount or DocumentFilterField.VersionFileSize;
            var date = field is DocumentFilterField.FilingDate or DocumentFilterField.DocumentDate or DocumentFilterField.VersionDate;
            var ordered = op is DocumentFilterOperator.GreaterThan or DocumentFilterOperator.GreaterOrEqual
                or DocumentFilterOperator.LessThan or DocumentFilterOperator.LessOrEqual;

            if (op == DocumentFilterOperator.Contains && (date || numeric || field == DocumentFilterField.WorkflowState))
            {
                throw new FormatException($"'~' applies to text fields, not {FieldName(field)}.");
            }

            if (ordered && !date && !numeric)
            {
                throw new FormatException($"'{OperatorText(op)}' applies to dates and numeric fields (sensitivityRank, versionCount, versionFileSize), not {FieldName(field)}.");
            }

            if (valueCount > 1 && op != DocumentFilterOperator.In)
            {
                throw new FormatException("Only 'in (…)' takes more than one value.");
            }
        }

        private static void ValidateValue(DocumentFilterField field, string value)
        {
            switch (field)
            {
                case DocumentFilterField.SensitivityRank or DocumentFilterField.VersionCount:
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        throw new FormatException($"{FieldName(field)} takes a number, not '{value}'.");
                    }

                    break;
                case DocumentFilterField.VersionFileSize:
                    if (!DocumentSize.TryParse(value, out _))
                    {
                        throw new FormatException($"{FieldName(field)} takes a size (B, KB, MB, GB or TB), not '{value}'.");
                    }

                    break;
                case DocumentFilterField.FilingDate or DocumentFilterField.VersionDate:
                    if (!DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                        && !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        throw new FormatException($"{FieldName(field)} takes a date (yyyy-MM-dd), not '{value}'.");
                    }

                    break;
                case DocumentFilterField.DocumentDate:
                    if (!DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                        && !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        throw new FormatException($"documentDate takes a date (yyyy-MM-dd) or a date and time, not '{value}'.");
                    }

                    break;
            }
        }

        private DocumentFilterCondition Record(DocumentFilterCondition condition)
        {
            _conditions.Add(condition);
            Conditions = _conditions;
            return condition;
        }

        private bool IsWord(string keyword) =>
            !AtEnd && _tokens[_position].Kind == TokenKind.Word && string.Equals(_tokens[_position].Text, keyword, StringComparison.OrdinalIgnoreCase);

        private string Next()
        {
            if (AtEnd)
            {
                throw new FormatException("Unexpected end of filter.");
            }

            var token = _tokens[_position++];
            return token.Kind switch
            {
                TokenKind.Word or TokenKind.Operator => token.Text,
                _ => throw new FormatException($"Expected a word, found '{token.Text}'."),
            };
        }

        private string NextValue(DocumentFilterField field)
        {
            if (AtEnd)
            {
                throw new FormatException("Unexpected end of filter.");
            }

            var token = _tokens[_position++];
            var value = token.Kind switch
            {
                TokenKind.Word or TokenKind.Quoted => token.Text,
                _ => throw new FormatException($"Expected a value, found '{token.Text}'."),
            };

            // `versionFileSize > 10 MB`: the unit is its own token, glued back onto the number when the field takes a
            // size. Any following word is glued EXCEPT the connectives, so a wrong unit is named in the refusal
            // (`takes a size … not '10 parsecs'`) instead of surfacing as an unexpected word.
            if (field == DocumentFilterField.VersionFileSize && token.Kind == TokenKind.Word
                && !AtEnd && _tokens[_position].Kind == TokenKind.Word && !IsWord("AND") && !IsWord("OR"))
            {
                value += $" {_tokens[_position++].Text}";
            }

            return value;
        }


        private void Expect(TokenKind kind)
        {
            if (AtEnd || _tokens[_position].Kind != kind)
            {
                throw new FormatException($"Expected '{kind}'.");
            }

            _position++;
        }
    }
}
