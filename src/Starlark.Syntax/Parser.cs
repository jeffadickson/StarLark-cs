using System.Runtime.CompilerServices;

namespace Starlark.Syntax;

/// <summary>
/// Recursive descent + Pratt expression parser for Starlark.
/// <para>
/// The grammar is the official Starlark language specification
/// (https://github.com/bazelbuild/starlark/blob/master/spec.md#grammar-reference). Production names here
/// (<c>ParseDefStmt</c>, <c>ParseSimpleStmt</c>, <c>ParseTest</c>, <c>ParseOrTest</c>, <c>ParseAtom</c>,
/// <c>ParseForClause</c>, ...) mirror the non-terminals in that grammar. Operator precedence uses the
/// Pratt algorithm from matklad's "Simple but Powerful Pratt Parsing".
/// </para>
/// <para>
/// Nesting is limited, as in Starlark-Go: every recursive path calls <see cref="Enter"/>, which counts one level and fails
/// with "excessive nesting" past <see cref="SyntaxLimits.MaxNesting"/> (or when the thread is about to run out of stack), so no
/// input can overflow the stack. A level is a bracket, parenthesis or brace; a block; a lambda; an <c>elif</c>; the operand of
/// a unary operator or <c>not</c>; the right operand of a binary operator; the <c>else</c> branch of a conditional; one
/// <c>.name</c>, <c>[index]</c> or <c>(call)</c> suffix; an f-string field. A chain of binary operators of the same
/// precedence (<c>a + b + c</c>) is parsed by a loop and is not nesting. The test <c>NestingLimitTests.EveryCycleInTheParserCallGraphCallsEnter</c>
/// checks that every cycle in this file's call graph passes through a method that calls <see cref="Enter"/>.
/// </para>
/// </summary>
internal sealed class Parser
{
    private readonly IEnumerator<Lexeme> _tokens;
    private readonly ParserState _state;

    /// <summary>Levels of nesting entered and not yet left (see <see cref="Enter"/>).</summary>
    private int _depth;

    /// <summary>
    /// Counts one level of nesting. Fails with "excessive nesting" past <see cref="SyntaxLimits.MaxNesting"/> levels, or if the
    /// thread is close to running out of stack (a backstop for small thread stacks). Each call is paired with a
    /// <see cref="Leave"/> on the normal path; an error ends the parse, so nothing is left to unwind.
    /// </summary>
    private void Enter()
    {
        if (++_depth > SyntaxLimits.MaxNesting)
        {
            throw NestingError($"Parse error: excessive nesting: more than {SyntaxLimits.MaxNesting} levels of brackets, blocks or operators");
        }
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw NestingError($"Parse error: excessive nesting: the thread ran out of stack after {_depth} levels");
        }
    }

    private void Leave() => _depth--;

    private StarlarkSyntaxException NestingError(string message)
    {
        // A deferred lexer error (the lexer's own bracket limit) is the same failure, seen first.
        if (_pendingError is { } pending)
        {
            _pendingError = null;
            return pending;
        }
        return _current is { } c ? _state.MakeError(SpanOf(c.Start, c.End), message) : _state.MakeError(SpanOf(Pos, Pos), message);
    }

    /// <summary>Current token with its span; null at EOF (or after a deferred lexer error).</summary>
    private Lexeme? _current;

    /// <summary>Lazy lookahead buffer populated only when peeking ahead (e.g. for arrow lambdas).</summary>
    private List<Lexeme>? _lookahead;
    private int _laPos;

    /// <summary>Deferred lexer error encountered while advancing the token stream.</summary>
    private StarlarkSyntaxException? _pendingError;

    /// <summary>End offset of the last consumed token; used for EOF spans.</summary>
    private int _lastEnd;

    public Parser(IEnumerator<Lexeme> tokens, ParserState state)
    {
        _tokens = tokens;
        _state = state;
        _current = NextFrom();
    }

    private Lexeme? NextFromRaw() => _tokens.MoveNext() ? _tokens.Current : null;

    private Lexeme? NextFrom()
    {
        var l = NextFromRaw();
        if (l is null)
        {
            return null;
        }
        if (l.Value.IsError)
        {
            _pendingError = l.Value.Error;
            return null;
        }
        return l;
    }

    private void Advance()
    {
        if (_current is { } c)
        {
            _lastEnd = c.End;
        }
        if (_lookahead is not null && _laPos < _lookahead.Count)
        {
            var next = _lookahead[_laPos++];
            if (_laPos == _lookahead.Count)
            {
                _lookahead.Clear();
                _laPos = 0;
            }
            if (next.IsError)
            {
                _pendingError = next.Error;
                _current = null;
            }
            else
            {
                _current = next;
            }
            return;
        }
        // A deferred error stays the first one.
        _current = _pendingError is null ? NextFrom() : null;
    }

    /// <summary>Consume and return the current token.</summary>
    private Lexeme Take()
    {
        var old = _current!.Value;
        Advance();
        return old;
    }

    private TokenKind? Peek => _current?.Token!.Kind;

    private bool PeekIs(TokenKind k) => _current is { } c && c.Token!.Kind == k;

    private TokenKind? PeekAt(int offset)
    {
        if (offset == 0) return _current?.Token!.Kind;
        if (_current is null || _pendingError is not null) return null;
        _lookahead ??= [];
        int needed = _laPos + offset;
        while (_lookahead.Count < needed)
        {
            if (_lookahead.Count > 0 && _lookahead[^1].IsError) return null;
            var next = NextFromRaw();
            if (next is null) return null;
            _lookahead.Add(next.Value);
        }
        var target = _lookahead[needed - 1];
        return target.IsError ? null : target.Token!.Kind;
    }

    private int Pos => _current?.Start ?? _lastEnd;

    private Span SpanOf(int l, int r) => new(l, r);

    private void Expect(TokenKind k)
    {
        if (!PeekIs(k))
        {
            throw ErrorExpected(Token.Of(k).ToString());
        }
        Advance();
    }

    private bool Eat(TokenKind k)
    {
        if (PeekIs(k))
        {
            Advance();
            return true;
        }
        return false;
    }

    private void SkipNewlines()
    {
        while (Eat(TokenKind.Newline))
        {
        }
    }

    private StarlarkSyntaxException ErrorExpected(string what)
    {
        if (_pendingError is { } pending)
        {
            _pendingError = null;
            return pending;
        }
        if (_current is { } c)
        {
            return _state.MakeError(SpanOf(c.Start, c.End), $"Parse error: unexpected {c.Token}, expected {what}");
        }
        int pos = Pos;
        return _state.MakeError(SpanOf(pos, pos), $"Parse error: unexpected end of file, expected {what}");
    }

    private StarlarkSyntaxException ErrorAt(int start, int end, string message) =>
        _state.MakeError(SpanOf(start, end), message);

    // ==================== Top-level ====================

    public Stmt ParseModule()
    {
        SkipNewlines();
        int l = Pos;
        var stmts = new List<Stmt>();
        while (_current is not null)
        {
            stmts.Add(ParseStmt());
            SkipNewlines();
        }
        int r = _lastEnd;
        if (_pendingError is { } err)
        {
            throw err;
        }
        return GrammarUtil.Statements(stmts, l, r);
    }

    // ==================== Statements ====================

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseStmt() => Peek switch
    {
        TokenKind.Def => ParseDefStmt(),
        TokenKind.If => ParseIfStmt(),
        TokenKind.For => ParseForStmt(),
        _ => ParseSimpleStmt(),
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseDefStmt()
    {
        int l = Pos;
        Advance(); // def
        var name = ParseAssignIdent();
        Expect(TokenKind.OpeningRound);
        var parameters = ParseCommaSeparatedDefParams();
        Expect(TokenKind.ClosingRound);
        TypeExpr? returnType = Eat(TokenKind.MinusGreater) ? ParseTypeExpr() : null;
        Expect(TokenKind.Colon);
        var body = ParseSuite();
        return new DefStmt(name, parameters, returnType, body, SpanOf(l, _lastEnd));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseIfStmt()
    {
        int l = Pos;
        Advance(); // if
        return ParseIfBody(l);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseIfBody(int l)
    {
        var cond = ParseTest();
        Expect(TokenKind.Colon);
        var suite = ParseSuite();
        int r = _lastEnd;
        switch (Peek)
        {
            case TokenKind.Elif:
            {
                var elseClause = ParseElif();
                return new IfStmt(cond, suite, elseClause, SpanOf(l, elseClause.Span.End));
            }
            case TokenKind.Else:
            {
                Advance();
                Expect(TokenKind.Colon);
                var elseSuite = ParseSuite();
                return new IfStmt(cond, suite, elseSuite, SpanOf(l, _lastEnd));
            }
            default:
                return new IfStmt(cond, suite, null, SpanOf(l, r));
        }
    }

    /// <summary>
    /// An <c>elif</c> clause, which becomes an <c>if</c> nested in the <c>else</c> branch of the one before. It counts as a
    /// level of nesting because the tree really does nest one level per clause, and every statement walker (the evaluator,
    /// the resolver, the checker) recurses through it. Starlark-Go builds the same tree but does not count it, so it accepts
    /// longer chains (see docs/DEVIATIONS.md).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseElif()
    {
        Enter();
        int l = Pos;
        Advance(); // elif
        var stmt = ParseIfBody(l);
        Leave();
        return stmt;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseForStmt()
    {
        int l = Pos;
        Advance(); // for
        var varExpr = ParseExprList();
        Expect(TokenKind.In);
        var over = ParseTest();
        Expect(TokenKind.Colon);
        var body = ParseSuite();
        int r = _lastEnd;
        var variable = GrammarUtil.CheckAssign(_state, varExpr);
        return new ForStmt(variable, over, body, SpanOf(l, r));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseSuite()
    {
        Enter();
        var suite = ParseSuiteBody();
        Leave();
        return suite;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseSuiteBody()
    {
        if (!PeekIs(TokenKind.Newline))
        {
            // Simple suite on the same line.
            return ParseSimpleStmt();
        }
        SkipNewlines();
        Expect(TokenKind.Indent);
        SkipNewlines();
        int l = Pos;
        var stmts = new List<Stmt>();
        while (true)
        {
            stmts.Add(ParseStmt());
            SkipNewlines();
            if (PeekIs(TokenKind.Dedent) || _current is null)
            {
                break;
            }
        }
        int r = _lastEnd;
        Eat(TokenKind.Dedent);
        return GrammarUtil.Statements(stmts, l, r);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseSimpleStmt()
    {
        int l = Pos;
        var stmts = new List<Stmt> { ParseSmallStmt() };
        while (Eat(TokenKind.Semicolon))
        {
            if (PeekIs(TokenKind.Newline) || _current is null)
            {
                break;
            }
            stmts.Add(ParseSmallStmt());
        }
        Expect(TokenKind.Newline);
        int r = _lastEnd;
        return stmts.Count == 1 ? stmts[0] : new StatementsStmt(stmts, SpanOf(l, r));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseSmallStmt()
    {
        int l = Pos;
        switch (Peek)
        {
            case TokenKind.Return:
            {
                Advance();
                Expr? expr = Peek is TokenKind.Newline or TokenKind.Semicolon or null ? null : ParseTestList(false);
                return new ReturnStmt(expr, SpanOf(l, _lastEnd));
            }
            case TokenKind.Break:
                Advance();
                return new BreakStmt(SpanOf(l, _lastEnd));
            case TokenKind.Continue:
                Advance();
                return new ContinueStmt(SpanOf(l, _lastEnd));
            case TokenKind.Pass:
                Advance();
                return new PassStmt(SpanOf(l, _lastEnd));
            case TokenKind.Load:
                return ParseLoadStmt();
            default:
                return ParseAssignOrExprStmt();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Stmt ParseAssignOrExprStmt()
    {
        int l = Pos;
        var first = ParseTest();
        bool lhsIsExprList = PeekIs(TokenKind.Comma);
        var lhs = lhsIsExprList ? ParseTestListTail(l, first, false) : first;

        // Type annotation.
        TypeExpr? ty = Eat(TokenKind.Colon) ? ParseTypeExpr() : null;

        if (TryParseAssignOp(out var op))
        {
            var rhs = ParseTestList(false);
            int r = _lastEnd;
            return GrammarUtil.CheckAssignment(_state, lhs, ty, op, rhs, SpanOf(l, r));
        }
        if (lhsIsExprList || ty is not null)
        {
            throw ErrorExpected("assignment operator");
        }
        return new ExpressionStmt(lhs, SpanOf(l, _lastEnd));
    }

    /// <summary>Consumes an assignment operator if present. <paramref name="op"/> is null for plain <c>=</c>.</summary>
    private bool TryParseAssignOp(out AssignOp? op)
    {
        op = Peek switch
        {
            TokenKind.PlusEqual => AssignOp.Add,
            TokenKind.MinusEqual => AssignOp.Subtract,
            TokenKind.StarEqual => AssignOp.Multiply,
            TokenKind.SlashEqual => AssignOp.Divide,
            TokenKind.SlashSlashEqual => AssignOp.FloorDivide,
            TokenKind.PercentEqual => AssignOp.Percent,
            TokenKind.AmpersandEqual => AssignOp.BitAnd,
            TokenKind.PipeEqual => AssignOp.BitOr,
            TokenKind.CaretEqual => AssignOp.BitXor,
            TokenKind.LessLessEqual => AssignOp.LeftShift,
            TokenKind.GreaterGreaterEqual => AssignOp.RightShift,
            _ => null,
        };
        if (op is null && Peek != TokenKind.Equal)
        {
            return false;
        }
        Advance();
        return true;
    }

    private Stmt ParseLoadStmt()
    {
        int l = Pos;
        Advance(); // load
        Expect(TokenKind.OpeningRound);
        var module = ParseStringLiteral();

        // Empty load: load("module")
        if (Eat(TokenKind.ClosingRound))
        {
            return GrammarUtil.CheckLoad0(module, _state, l, _lastEnd);
        }

        Expect(TokenKind.Comma);

        var args = new List<LoadArg>();
        while (!PeekIs(TokenKind.ClosingRound))
        {
            var (local, their) = ParseLoadSymbol();
            if (PeekIs(TokenKind.Comma))
            {
                int cl = Pos;
                Advance();
                args.Add(new LoadArg(local, their, SpanOf(cl, _lastEnd)));
            }
            else
            {
                // Last symbol without a trailing comma.
                Expect(TokenKind.ClosingRound);
                args.Add(new LoadArg(local, their, null));
                return new LoadStmt(module, args, SpanOf(l, _lastEnd));
            }
        }

        Expect(TokenKind.ClosingRound);
        int r = _lastEnd;
        return args.Count == 0
            ? GrammarUtil.CheckLoad0(module, _state, l, r)
            : new LoadStmt(module, args, SpanOf(l, r));
    }

    private (AssignIdent, AstString) ParseLoadSymbol()
    {
        switch (Peek)
        {
            // Either `ident = "name"` ...
            case TokenKind.Identifier:
            {
                var id = Take();
                if (Eat(TokenKind.Equal))
                {
                    var their = ParseStringLiteral();
                    return (new AssignIdent(id.Token!.Text!, SpanOf(id.Start, id.End)), their);
                }
                throw ErrorAt(id.Start, id.End, "Parse error: expected string literal in load statement");
            }
            // ... or just `"name"`.
            case TokenKind.String:
            {
                var s = ParseStringLiteral();
                return (new AssignIdent(s.Value, s.Span), s);
            }
            default:
                throw ErrorExpected("string literal or identifier");
        }
    }

    // ==================== Expressions ====================

    /// <summary>
    /// A comma-separated list of <c>Test</c>s, producing a tuple if there is more than one or a trailing comma.
    /// With <paramref name="allowTrailingComma"/> false, an unparenthesised tuple ending in a comma is rejected.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseTestList(bool allowTrailingComma)
    {
        int l = Pos;
        var first = ParseTest();
        return PeekIs(TokenKind.Comma) ? ParseTestListTail(l, first, allowTrailingComma) : first;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseTestListTail(int l, Expr first, bool allowTrailingComma)
    {
        var items = new List<Expr> { first };
        bool trailingComma = false;
        while (Eat(TokenKind.Comma))
        {
            trailingComma = true;
            if (IsTestStart())
            {
                items.Add(ParseTest());
                trailingComma = false;
            }
            else
            {
                break;
            }
        }
        int r = _lastEnd;
        if (items.Count == 1 && !trailingComma)
        {
            return items[0];
        }
        if (trailingComma && !allowTrailingComma)
        {
            return GrammarUtil.RejectUnparenthesizedTupleTrailingComma(_state, l, r);
        }
        return new TupleExpr(items, SpanOf(l, r));
    }

    /// <summary>
    /// A comma-separated list of <c>Expr</c> (BitOr level), for assignment targets and <c>for</c> variables.
    /// Excludes comparisons, <c>and</c>, <c>or</c>, <c>not</c>, <c>in</c>. A trailing comma is always rejected.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseExprList()
    {
        int l = Pos;
        var first = ParseBitOrExpr();
        if (!PeekIs(TokenKind.Comma))
        {
            return first;
        }
        var items = new List<Expr> { first };
        bool trailingComma = false;
        while (Eat(TokenKind.Comma))
        {
            trailingComma = true;
            if (IsExprStart())
            {
                items.Add(ParseBitOrExpr());
                trailingComma = false;
            }
            else
            {
                break;
            }
        }
        int r = _lastEnd;
        if (trailingComma)
        {
            return GrammarUtil.RejectUnparenthesizedTupleTrailingComma(_state, l, r);
        }
        return new TupleExpr(items, SpanOf(l, r));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseBitOrExpr()
    {
        var lhs = ParseUnary();
        // BitOr has left binding power 7, which excludes comparisons (5) and and/or (1-4).
        return ContinueInfix(lhs, 7);
    }

    private bool IsTestStart() => IsExprStart() || PeekIs(TokenKind.Lambda);

    private bool IsExprStart() => Peek is
        TokenKind.Identifier or TokenKind.Int or TokenKind.Float or TokenKind.String or TokenKind.Bytes
        or TokenKind.FStringStart or TokenKind.OpeningRound or TokenKind.OpeningSquare or TokenKind.OpeningCurly
        or TokenKind.Plus or TokenKind.Minus or TokenKind.Tilde or TokenKind.Not or TokenKind.Ellipsis;

    /// <summary>A <c>Test</c>: includes the ternary, keyword lambda, and arrow lambda.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseTest()
    {
        if (PeekIs(TokenKind.Lambda))
        {
            return ParseLambda();
        }
        if (IsArrowLambdaStart())
        {
            return ParseArrowLambda(allowTernaryBody: true);
        }
        return ContinueTernary(ParseExpr(0));
    }

    /// <summary>An <c>OrTest</c>, used in a ternary condition and comprehension <c>if</c> clauses.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseOrTest() => ParseExpr(0);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseLambda() => ParseLambda(allowTernaryBody: true);

    /// <summary>A lambda whose body is not allowed to be a ternary (<c>x if y else z</c>), used where a following <c>if</c> must be left alone.</summary>
    private Expr ParseLambdaNoCondition() => ParseLambda(allowTernaryBody: false);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseLambda(bool allowTernaryBody)
    {
        Enter();
        int l = Pos;
        Advance(); // lambda
        var parameters = ParseCommaSeparatedLambdaParams();
        Expect(TokenKind.Colon);
        var body = ParseLambdaBodyExpr(allowTernaryBody);
        Leave();
        return new LambdaExpr(parameters, body, SpanOf(l, _lastEnd));
    }

    private Expr ParseLambdaBodyExpr(bool allowTernaryBody) =>
        allowTernaryBody
            ? ParseTest()
            : PeekIs(TokenKind.Lambda) ? ParseLambdaNoCondition()
            : IsArrowLambdaStart() ? ParseArrowLambda(allowTernaryBody: false)
            : ParseOrTest();

    /// <summary>
    /// Returns true if the upcoming tokens start an arrow lambda (<c>x =&gt; ...</c> or <c>(...) =&gt; ...</c>).
    /// Rejects non-parameter parenthesized expressions (e.g. <c>((x))</c>, <c>(a + b)</c>, <c>(f(x))</c>) in O(1) tokens.
    /// </summary>
    private bool IsArrowLambdaStart()
    {
        var k = Peek;
        if (k == TokenKind.Identifier)
        {
            return PeekAt(1) == TokenKind.FatArrow;
        }
        if (k == TokenKind.OpeningRound)
        {
            return IsParenArrowLambdaStart();
        }
        return false;
    }

    private bool IsParenArrowLambdaStart()
    {
        var first = PeekAt(1);
        if (first == TokenKind.ClosingRound)
        {
            return PeekAt(2) == TokenKind.FatArrow;
        }
        if (first is not (TokenKind.Identifier or TokenKind.Star or TokenKind.StarStar or TokenKind.Slash))
        {
            return false;
        }
        int depth = 1;
        bool inDefault = false;
        for (int i = 1; ; i++)
        {
            var tok = PeekAt(i);
            if (tok is null) return false;
            if (depth == 1)
            {
                if (!inDefault)
                {
                    switch (tok.Value)
                    {
                        case TokenKind.ClosingRound:
                            return PeekAt(i + 1) == TokenKind.FatArrow;
                        case TokenKind.Equal:
                            inDefault = true;
                            break;
                        case TokenKind.Identifier:
                        case TokenKind.Comma:
                        case TokenKind.Star:
                        case TokenKind.StarStar:
                        case TokenKind.Slash:
                            break;
                        default:
                            return false;
                    }
                }
                else
                {
                    switch (tok.Value)
                    {
                        case TokenKind.ClosingRound:
                            return PeekAt(i + 1) == TokenKind.FatArrow;
                        case TokenKind.Comma:
                            inDefault = false;
                            break;
                        case TokenKind.OpeningRound:
                        case TokenKind.OpeningSquare:
                        case TokenKind.OpeningCurly:
                            depth++;
                            break;
                        case TokenKind.ClosingSquare:
                        case TokenKind.ClosingCurly:
                            return false;
                    }
                }
            }
            else
            {
                switch (tok.Value)
                {
                    case TokenKind.OpeningRound:
                    case TokenKind.OpeningSquare:
                    case TokenKind.OpeningCurly:
                        depth++;
                        break;
                    case TokenKind.ClosingRound:
                    case TokenKind.ClosingSquare:
                    case TokenKind.ClosingCurly:
                        depth--;
                        break;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseArrowLambda(bool allowTernaryBody)
    {
        Enter();
        int l = Pos;
        List<Parameter> parameters;
        if (PeekIs(TokenKind.Identifier))
        {
            var id = Take();
            var span = SpanOf(id.Start, id.End);
            parameters = [new Parameter(ParameterKind.Normal, new AssignIdent(id.Token!.Text!, span), null, null, span)];
        }
        else
        {
            Expect(TokenKind.OpeningRound);
            parameters = ParseParams(TokenKind.ClosingRound, allowTypes: false);
            Expect(TokenKind.ClosingRound);
        }
        Expect(TokenKind.FatArrow);
        var body = ParseLambdaBodyExpr(allowTernaryBody);
        Leave();
        return new LambdaExpr(parameters, body, SpanOf(l, _lastEnd), isArrow: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseArrowLambdaBody(int startPos, List<Parameter> parameters, bool allowTernaryBody)
    {
        Enter();
        var body = ParseLambdaBodyExpr(allowTernaryBody);
        Leave();
        return new LambdaExpr(parameters, body, SpanOf(startPos, _lastEnd), isArrow: true);
    }

    // ==================== Pratt Expression Parser ====================

    private static bool IsComparison(BinOp op) => op is
        BinOp.Equal or BinOp.NotEqual or BinOp.Less or BinOp.Greater or BinOp.LessOrEqual
        or BinOp.GreaterOrEqual or BinOp.In or BinOp.NotIn;

    /// <summary>
    /// Starlark forbids chained comparisons such as <c>a &lt; b &lt; c</c>, because comparisons are not associative.
    /// </summary>
    private void RejectChainedComparison()
    {
        if (Peek is { } k && InfixBindingPower(k) is { } p && IsComparison(p.Op))
        {
            throw ErrorExpected("end of expression (comparisons are not associative in Starlark)");
        }
    }

    /// <summary>
    /// Binding powers encoding the Starlark operator precedence table (lowest precedence = lowest power).
    /// For left-associative operators <c>Left &lt; Right</c>; for the non-associative comparisons they are
    /// equal in spirit, with chains rejected by <see cref="RejectChainedComparison"/>.
    /// </summary>
    private static (BinOp Op, int Left, int Right)? InfixBindingPower(TokenKind k) => k switch
    {
        TokenKind.Or => (BinOp.Or, 1, 2),
        TokenKind.And => (BinOp.And, 3, 4),
        TokenKind.EqualEqual => (BinOp.Equal, 5, 6),
        TokenKind.BangEqual => (BinOp.NotEqual, 5, 6),
        TokenKind.LessThan => (BinOp.Less, 5, 6),
        TokenKind.GreaterThan => (BinOp.Greater, 5, 6),
        TokenKind.LessEqual => (BinOp.LessOrEqual, 5, 6),
        TokenKind.GreaterEqual => (BinOp.GreaterOrEqual, 5, 6),
        TokenKind.In => (BinOp.In, 5, 6),
        TokenKind.Not => (BinOp.NotIn, 5, 6), // `not in`, handled specially
        TokenKind.Pipe => (BinOp.BitOr, 7, 8),
        TokenKind.Caret => (BinOp.BitXor, 9, 10),
        TokenKind.Ampersand => (BinOp.BitAnd, 11, 12),
        TokenKind.LessLess => (BinOp.LeftShift, 13, 14),
        TokenKind.GreaterGreater => (BinOp.RightShift, 13, 14),
        TokenKind.Plus => (BinOp.Add, 15, 16),
        TokenKind.Minus => (BinOp.Subtract, 15, 16),
        TokenKind.Star => (BinOp.Multiply, 17, 18),
        TokenKind.Percent => (BinOp.Percent, 17, 18),
        TokenKind.Slash => (BinOp.Divide, 17, 18),
        TokenKind.SlashSlash => (BinOp.FloorDivide, 17, 18),
        _ => null,
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseExpr(int minBp)
    {
        // `not` is a prefix operator at the level of comparisons: NotTest = "not" NotTest | CompTest,
        // so `not x in y` parses as `not (x in y)`.
        var lhs = PeekIs(TokenKind.Not) && minBp <= 5 ? ParseNot() : ParseUnary();
        return ContinueInfix(lhs, minBp);
    }

    /// <summary><c>not x</c>: a level of nesting.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseNot()
    {
        Enter();
        int l = Pos;
        Advance(); // not
        var e = ParseExpr(5);
        Leave();
        return new NotExpr(e, SpanOf(l, _lastEnd));
    }

    /// <summary>Continue parsing infix operators on an already-parsed left-hand side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ContinueInfix(Expr lhs, int minBp)
    {
        while (Peek is { } kind)
        {
            if (kind == TokenKind.Not)
            {
                // `not in` is a two-token operator.
                const int leftBp = 5;
                const int rightBp = 6;
                if (leftBp < minBp)
                {
                    break;
                }
                Advance();
                if (!PeekIs(TokenKind.In))
                {
                    throw ErrorExpected("'in' after 'not'");
                }
                Advance();
                var rhs = ParseRightOperand(rightBp);
                lhs = new BinaryExpr(lhs, BinOp.NotIn, rhs, SpanOf(lhs.Span.Begin, rhs.Span.End));
                RejectChainedComparison();
                continue;
            }

            if (InfixBindingPower(kind) is not { } p)
            {
                break;
            }
            if (p.Left < minBp)
            {
                break;
            }
            Advance(); // operator
            var right = ParseRightOperand(p.Right);
            lhs = new BinaryExpr(lhs, p.Op, right, SpanOf(lhs.Span.Begin, right.Span.End));
            if (IsComparison(p.Op))
            {
                RejectChainedComparison();
            }
        }
        return lhs;
    }

    /// <summary>
    /// The right operand of a binary operator: a level of nesting, since the tree grows one deeper on the right. A chain of
    /// operators of one precedence (<c>a + b + c</c>) is parsed by the loop in <see cref="ContinueInfix"/> and grows on the
    /// left, so it does not accumulate depth here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseRightOperand(int minBp)
    {
        Enter();
        var right = ParseExpr(minBp);
        Leave();
        return right;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseUnary() =>
        Peek is TokenKind.Plus or TokenKind.Minus or TokenKind.Tilde ? ParseUnaryOperator() : ParsePrimary();

    /// <summary><c>-x</c>, <c>+x</c>, <c>~x</c>: a level of nesting.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseUnaryOperator()
    {
        Enter();
        int l = Pos;
        var kind = Take().Token!.Kind;
        var operand = ParseUnary();
        var span = SpanOf(l, _lastEnd);
        Leave();
        return kind switch
        {
            TokenKind.Plus => new PlusExpr(operand, span),
            TokenKind.Minus => new MinusExpr(operand, span),
            _ => new BitNotExpr(operand, span),
        };
    }

    // ==================== Primary Expressions ====================

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParsePrimary() => ContinuePrimary(ParseAtom());

    /// <summary>
    /// Parse the <c>.attr</c>, <c>[index]</c> and <c>(call)</c> suffixes on an already-parsed expression. The loop builds a
    /// tree one level deeper per suffix, so each suffix counts as a level of nesting (Starlark-Go does not count them; see
    /// docs/DEVIATIONS.md). The levels are released together when the chain ends.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ContinuePrimary(Expr lhs)
    {
        int entered = 0;
        while (Peek is TokenKind.Dot or TokenKind.OpeningRound or TokenKind.OpeningSquare)
        {
            lhs = ParseSuffix(lhs);
            entered++;
        }
        _depth -= entered;
        return lhs;
    }

    /// <summary>
    /// One <c>.attr</c>, <c>(call)</c> or <c>[index]</c> suffix: a level of nesting that stays entered until the whole chain
    /// ends, since each suffix wraps the tree built so far (<see cref="ContinuePrimary"/> leaves them all at once).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseSuffix(Expr lhs)
    {
        Enter();
        int l = lhs.Span.Begin;
        switch (Take().Token!.Kind)
        {
            case TokenKind.Dot:
            {
                var ident = ParseIdentifierString();
                return new DotExpr(lhs, ident, SpanOf(l, _lastEnd));
            }
            case TokenKind.OpeningRound:
            {
                var args = ParseCommaSeparatedArgs();
                Expect(TokenKind.ClosingRound);
                return CallValidation.CheckCall(lhs, args, _state, SpanOf(l, _lastEnd));
            }
            default:
                return ParseIndexOrSlice(lhs, l);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr? ParseOptionalSliceBound(TokenKind terminator1, TokenKind? terminator2 = null)
    {
        if (PeekIs(terminator1) || (terminator2 is { } t2 && PeekIs(t2)))
        {
            return null;
        }
        return ParseTest();
    }

    /// <summary>After <c>:</c>: parses <c>[stop][:[step]]]</c> and the closing bracket.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr FinishSlice(Expr target, Expr? start, int l)
    {
        var stop = ParseOptionalSliceBound(TokenKind.ClosingSquare, TokenKind.Colon);
        Expr? step = null;
        if (Eat(TokenKind.Colon))
        {
            step = ParseOptionalSliceBound(TokenKind.ClosingSquare);
        }
        Expect(TokenKind.ClosingSquare);
        return new SliceExpr(target, start, stop, step, SpanOf(l, _lastEnd));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseIndexOrSlice(Expr expr, int l)
    {
        // [:...] — slice with no start.
        if (Eat(TokenKind.Colon))
        {
            return FinishSlice(expr, null, l);
        }

        var first = ParseTest();
        switch (Peek)
        {
            case TokenKind.Colon:
                Advance();
                return FinishSlice(expr, first, l);
            case TokenKind.Comma:
            {
                // [a, b]
                Advance();
                var second = ParseTest();
                Expect(TokenKind.ClosingSquare);
                return new Index2Expr(expr, first, second, SpanOf(l, _lastEnd));
            }
            default:
                Expect(TokenKind.ClosingSquare);
                return new IndexExpr(expr, first, SpanOf(l, _lastEnd));
        }
    }

    /// <summary>An atom. A bracket, parenthesis, brace or f-string is a level of nesting.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseAtom()
    {
        switch (Peek)
        {
            case TokenKind.OpeningRound or TokenKind.OpeningSquare or TokenKind.OpeningCurly or TokenKind.FStringStart:
                return ParseNestedAtom();
            case TokenKind.Identifier or TokenKind.Int or TokenKind.Float or TokenKind.String or TokenKind.Bytes or TokenKind.Ellipsis:
                return ParseLiteralAtom();
            default:
                throw ErrorExpected("expression");
        }
    }

    /// <summary>A parenthesised expression or tuple, a list, a dict or an f-string: a level of nesting.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseNestedAtom()
    {
        Enter();
        Expr result;
        switch (Peek)
        {
            case TokenKind.FStringStart:
                result = ParseFString();
                break;
            case TokenKind.OpeningSquare:
                result = ParseListOrComprehension();
                break;
            case TokenKind.OpeningCurly:
                result = ParseDictOrComprehension();
                break;
            default:
                result = ParseParenthesized();
                break;
        }
        Leave();
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseParenthesized()
    {
        int l = Pos;
        Advance(); // (
        if (Eat(TokenKind.ClosingRound))
        {
            return new TupleExpr([], SpanOf(l, _lastEnd));
        }
        var expr = ParseTestList(true);
        Expect(TokenKind.ClosingRound);
        return expr; // parenthesised expressions keep their inner span
    }

    /// <summary>A name or a literal: no recursion, so its frame (with a local per token kind) is never on the stack twice.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Expr ParseLiteralAtom()
    {
        switch (Peek)
        {
            case TokenKind.Identifier:
            {
                var t = Take();
                return new IdentExpr(t.Token!.Text!, SpanOf(t.Start, t.End));
            }
            case TokenKind.Int:
            {
                var t = Take();
                return new IntLiteral(t.Token!.IntValue, SpanOf(t.Start, t.End));
            }
            case TokenKind.Float:
            {
                var t = Take();
                return new FloatLiteral(t.Token!.FloatValue, SpanOf(t.Start, t.End));
            }
            case TokenKind.String:
            {
                var s = ParseStringLiteral();
                return new StringLiteral(s.Value, s.Span);
            }
            case TokenKind.Bytes:
            {
                var t = Take();
                return new BytesLiteral(t.Token!.BytesValue!, SpanOf(t.Start, t.End));
            }
            default:
            {
                var t = Take();
                return new EllipsisLiteral(SpanOf(t.Start, t.End));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseFString()
    {
        var start = Take();
        int l = start.Start;
        var parts = new List<FStringElement>();
        while (Peek is not (TokenKind.FStringEnd or null))
        {
            if (PeekIs(TokenKind.FStringText))
            {
                parts.Add(new FStringElement.Text(Take().Token!.Text!));
            }
            else if (PeekIs(TokenKind.FStringExprStart))
            {
                Advance();
                var expr = ParseTest();
                var conv = FStringConv.None;
                if (PeekIs(TokenKind.FStringBang))
                {
                    int bl = Pos;
                    Advance();
                    if (!PeekIs(TokenKind.Identifier))
                    {
                        throw GrammarUtil.FStringConvError(bl, Pos, _state);
                    }
                    var id = Take();
                    conv = id.Token!.Text switch
                    {
                        "s" => FStringConv.Str,
                        "r" => FStringConv.Repr,
                        _ => throw GrammarUtil.FStringConvError(bl, id.End, _state),
                    };
                }
                string? spec = null;
                if (PeekIs(TokenKind.FStringSpec))
                {
                    spec = Take().Token!.Text!;
                }
                Expect(TokenKind.FStringExprEnd);
                parts.Add(new FStringElement.Expression(expr, conv, spec));
            }
            else
            {
                break;
            }
        }
        Expect(TokenKind.FStringEnd);
        return GrammarUtil.FStringFromParts(parts, l, _lastEnd, _state);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseListOrComprehension()
    {
        int l = Pos;
        Advance(); // [
        if (Eat(TokenKind.ClosingSquare))
        {
            return new ListExpr([], SpanOf(l, _lastEnd));
        }

        var first = ParseTest();

        if (PeekIs(TokenKind.For))
        {
            var (forClause, clauses) = ParseCompClauses();
            Expect(TokenKind.ClosingSquare);
            return new ListComprehension(first, forClause, clauses, SpanOf(l, _lastEnd));
        }

        var items = new List<Expr> { first };
        while (Eat(TokenKind.Comma))
        {
            if (PeekIs(TokenKind.ClosingSquare))
            {
                break;
            }
            items.Add(ParseTest());
        }
        Expect(TokenKind.ClosingSquare);
        return new ListExpr(items, SpanOf(l, _lastEnd));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ParseDictOrComprehension()
    {
        int l = Pos;
        Advance(); // {
        if (Eat(TokenKind.ClosingCurly))
        {
            return new DictExpr([], SpanOf(l, _lastEnd));
        }

        var key = ParseTest();
        Expect(TokenKind.Colon);
        var value = ParseTest();

        if (PeekIs(TokenKind.For))
        {
            var (forClause, clauses) = ParseCompClauses();
            Expect(TokenKind.ClosingCurly);
            return new DictComprehension(key, value, forClause, clauses, SpanOf(l, _lastEnd));
        }

        var entries = new List<(Expr, Expr)> { (key, value) };
        while (Eat(TokenKind.Comma))
        {
            if (PeekIs(TokenKind.ClosingCurly))
            {
                break;
            }
            var k = ParseTest();
            Expect(TokenKind.Colon);
            var v = ParseTest();
            entries.Add((k, v));
        }
        Expect(TokenKind.ClosingCurly);
        return new DictExpr(entries, SpanOf(l, _lastEnd));
    }

    /// <summary>The <c>{CompClause}</c> tail of a comprehension: <c>for LoopVariables in Test | if Test</c>.</summary>
    private (ForClause, List<Clause>) ParseCompClauses()
    {
        var forClause = ParseForClause();
        var clauses = new List<Clause>();
        while (true)
        {
            if (PeekIs(TokenKind.For))
            {
                clauses.Add(new ForClauseClause(ParseForClause()));
            }
            else if (PeekIs(TokenKind.If))
            {
                Advance();
                // A condition may be a lambda (the grammar says `if Expression`), but not a ternary: `a if b else c` would clash
                // with the next `if` clause, so a lambda's body here stops before any `if`, as in Go.
                clauses.Add(new IfClause(ParseLambdaBodyExpr(allowTernaryBody: false)));
            }
            else
            {
                return (forClause, clauses);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ForClause ParseForClause()
    {
        Expect(TokenKind.For);
        var varExpr = ParseExprList();
        Expect(TokenKind.In);
        var over = ParseOrTest();
        return new ForClause(GrammarUtil.CheckAssign(_state, varExpr), over);
    }

    // ==================== Helpers ====================

    private AstString ParseIdentifierString()
    {
        if (!PeekIs(TokenKind.Identifier))
        {
            throw ErrorExpected("identifier");
        }
        var t = Take();
        return new AstString(t.Token!.Text!, SpanOf(t.Start, t.End));
    }

    private AssignIdent ParseAssignIdent()
    {
        var id = ParseIdentifierString();
        return new AssignIdent(id.Value, id.Span);
    }

    private AstString ParseStringLiteral()
    {
        if (!PeekIs(TokenKind.String))
        {
            throw ErrorExpected("string literal");
        }
        var t = Take();
        return new AstString(t.Token!.Text!, SpanOf(t.Start, t.End));
    }

    private TypeExpr ParseTypeExpr() => GrammarUtil.DialectCheckType(_state, ParseTest());

    private TypeExpr? ParseOptionalType() => Eat(TokenKind.Colon) ? ParseTypeExpr() : null;

    // ==================== Parameters ====================

    private List<Parameter> ParseCommaSeparatedDefParams() => ParseParams(TokenKind.ClosingRound, allowTypes: true);

    private List<Parameter> ParseCommaSeparatedLambdaParams() => ParseParams(TokenKind.Colon, allowTypes: false);

    private List<Parameter> ParseParams(TokenKind terminator, bool allowTypes)
    {
        var parameters = new List<Parameter>();
        if (PeekIs(terminator))
        {
            return parameters;
        }
        while (true)
        {
            parameters.Add(ParseParam(allowTypes));
            if (!Eat(TokenKind.Comma) || PeekIs(terminator))
            {
                break;
            }
        }
        return parameters;
    }

    private Parameter ParseParam(bool allowTypes)
    {
        int l = Pos;
        switch (Peek)
        {
            case TokenKind.Slash:
                Advance();
                return new Parameter(ParameterKind.Slash, null, null, null, SpanOf(l, _lastEnd));
            case TokenKind.StarStar:
            {
                Advance();
                var name = ParseAssignIdent();
                var ty = allowTypes ? ParseOptionalType() : null;
                return new Parameter(ParameterKind.KwArgs, name, ty, null, SpanOf(l, _lastEnd));
            }
            case TokenKind.Star:
            {
                Advance();
                if (PeekIs(TokenKind.Identifier))
                {
                    var name = ParseAssignIdent();
                    var ty = allowTypes ? ParseOptionalType() : null;
                    return new Parameter(ParameterKind.Args, name, ty, null, SpanOf(l, _lastEnd));
                }
                return new Parameter(ParameterKind.NoArgs, null, null, null, SpanOf(l, _lastEnd));
            }
            default:
            {
                var name = ParseAssignIdent();
                var ty = allowTypes ? ParseOptionalType() : null;
                Expr? def = Eat(TokenKind.Equal) ? ParseTest() : null;
                return new Parameter(ParameterKind.Normal, name, ty, def, SpanOf(l, _lastEnd));
            }
        }
    }

    // ==================== Arguments ====================

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Argument> ParseCommaSeparatedArgs()
    {
        var args = new List<Argument>();
        if (PeekIs(TokenKind.ClosingRound))
        {
            return args;
        }
        while (true)
        {
            args.Add(ParseArgument());
            if (!Eat(TokenKind.Comma) || PeekIs(TokenKind.ClosingRound))
            {
                break;
            }
        }
        return args;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Argument ParseArgument()
    {
        int l = Pos;
        switch (Peek)
        {
            case TokenKind.StarStar:
            {
                Advance();
                var e = ParseTest();
                return new StarStarArgument(e, SpanOf(l, _lastEnd));
            }
            case TokenKind.Star:
            {
                Advance();
                var e = ParseTest();
                return new StarArgument(e, SpanOf(l, _lastEnd));
            }
            case TokenKind.Identifier:
            {
                // `ident = expr` (named), `ident => expr` (arrow lambda), or a positional expression starting with an identifier.
                var id = Take();
                var span = SpanOf(id.Start, id.End);
                string name = id.Token!.Text!;
                if (Eat(TokenKind.Equal))
                {
                    var value = ParseTest();
                    return new NamedArgument(new AstString(name, span), value, SpanOf(l, _lastEnd));
                }
                if (Eat(TokenKind.FatArrow))
                {
                    var param = new Parameter(ParameterKind.Normal, new AssignIdent(name, span), null, null, span);
                    var lam = ParseArrowLambdaBody(l, [param], allowTernaryBody: true);
                    return new PositionalArgument(lam, SpanOf(l, _lastEnd));
                }
                // We already consumed the identifier: rebuild it and continue as a primary + infix + ternary.
                Expr expr = new IdentExpr(name, span);
                expr = ContinuePrimary(expr);
                expr = ContinueInfix(expr, 0);
                expr = ContinueTernary(expr);
                return new PositionalArgument(expr, SpanOf(l, _lastEnd));
            }
            default:
            {
                var e = ParseTest();
                return new PositionalArgument(e, SpanOf(l, _lastEnd));
            }
        }
    }

    /// <summary>Handle <c>expr if cond else expr</c> after the first expression.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Expr ContinueTernary(Expr expr)
    {
        if (!PeekIs(TokenKind.If))
        {
            return expr;
        }
        // The else branch nests: `a if b else c if d else e` is right-recursive.
        Enter();
        int l = expr.Span.Begin;
        Advance();
        var cond = ParseOrTest();
        Expect(TokenKind.Else);
        var elseExpr = ParseTest();
        Leave();
        return new IfExpr(cond, expr, elseExpr, SpanOf(l, _lastEnd));
    }
}
