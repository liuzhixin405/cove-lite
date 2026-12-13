namespace AgentDemo.Core.Tools.Builtin;

/// <summary>Evaluates arithmetic expressions exactly (decimal arithmetic, no floating-point surprises).</summary>
public static class ArithmeticEvaluator
{
    /// <summary>Longest accepted expression.</summary>
    public const int MaxExpressionLength = 200;

    /// <summary>
    /// Evaluates an expression with numbers, <c>+ - * / % ^</c>, unary minus and parentheses.
    /// Precedence from high to low: parentheses, unary minus, <c>^</c> (right-associative), <c>* / %</c>, <c>+ -</c>.
    /// The exponent of <c>^</c> must be an integer from 0 to 64.
    /// </summary>
    /// <param name="expression">The expression, at most <see cref="MaxExpressionLength"/> characters.</param>
    /// <param name="value">The result when evaluation succeeded.</param>
    /// <param name="error">The reason when it failed: 除数为零, 溢出, a syntax error with the position, ...</param>
    /// <returns><c>true</c> when the expression was evaluated.</returns>
    public static bool TryEvaluate(string? expression, out decimal value, out string error)
    {
        value = 0;
        error = "";
        if (string.IsNullOrWhiteSpace(expression))
        {
            error = "表达式为空";
            return false;
        }

        if (expression.Length > MaxExpressionLength)
        {
            error = $"表达式长度超过 {MaxExpressionLength}";
            return false;
        }

        try
        {
            var parser = new Parser(expression);
            var result = parser.ParseExpression();
            parser.SkipWhitespace();
            if (!parser.AtEnd)
            {
                throw new ArithmeticSyntaxException(parser.Position, "期望表达式结束");
            }

            value = result;
            return true;
        }
        catch (ArithmeticSyntaxException exception)
        {
            error = exception.Message;
            return false;
        }
        catch (ArithmeticDivisionByZeroException)
        {
            error = "除数为零";
            return false;
        }
        catch (OverflowException)
        {
            error = "溢出";
            return false;
        }
        catch (DivideByZeroException)
        {
            error = "除数为零";
            return false;
        }
    }

    private sealed class ArithmeticSyntaxException : Exception
    {
        public ArithmeticSyntaxException(int position, string message) : base($"位置 {position}：{message}")
        {
        }
    }

    private sealed class ArithmeticDivisionByZeroException : Exception
    {
    }

    /// <summary>
    /// Recursive-descent parser for arithmetic expressions.
    /// Grammar: expression := term (('+'|'-') term)* ; term := power (('*'|'/'|'%') power)* ;
    /// power := unary ('^' power)? ; unary := '-' unary | primary ; primary := number | '(' expression ')'.
    /// </summary>
    private sealed class Parser
    {
        private readonly string _text;
        private int _position;

        public Parser(string text)
        {
            _text = text;
            _position = 0;
        }

        public int Position => _position;
        public bool AtEnd => _position >= _text.Length;
        public void SkipWhitespace()
        {
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
            {
                _position++;
            }
        }

        private char PeekCharacter()
        {
            SkipWhitespace();
            return _position < _text.Length ? _text[_position] : '\0';
        }

        private char Eat(char expected)
        {
            var character = PeekCharacter();
            if (character != expected)
            {
                throw new ArithmeticSyntaxException(_position + 1, $"期望 '{expected}'");
            }

            _position++;
            return character;
        }

        /// <summary>Parses + and - (lowest precedence).</summary>
        public decimal ParseExpression()
        {
            var left = ParseTerm();
            while (true)
            {
                var character = PeekCharacter();
                if (character == '+')
                {
                    _position++;
                    left = checked(left + ParseTerm());
                }
                else if (character == '-')
                {
                    _position++;
                    left = checked(left - ParseTerm());
                }
                else
                {
                    break;
                }
            }

            return left;
        }

        /// <summary>Parses * / % (higher precedence than + -).</summary>
        private decimal ParseTerm()
        {
            var left = ParsePower();
            while (true)
            {
                var character = PeekCharacter();
                if (character == '*')
                {
                    _position++;
                    left = checked(left * ParsePower());
                }
                else if (character == '/')
                {
                    _position++;
                    var divisor = ParsePower();
                    if (divisor == 0)
                    {
                        throw new ArithmeticDivisionByZeroException();
                    }

                    left = checked(left / divisor);
                }
                else if (character == '%')
                {
                    _position++;
                    var divisor = ParsePower();
                    if (divisor == 0)
                    {
                        throw new ArithmeticDivisionByZeroException();
                    }

                    left = checked(left % divisor);
                }
                else
                {
                    break;
                }
            }

            return left;
        }

        /// <summary>Parses ^ (right-associative, higher precedence than * / %).</summary>
        private decimal ParsePower()
        {
            var baseValue = ParseUnary();
            if (PeekCharacter() == '^')
            {
                _position++;
                var exponent = ParsePower();
                return ComputePower(baseValue, exponent);
            }

            return baseValue;
        }

        /// <summary>Computes baseValue raised to an integer exponent.</summary>
        private decimal ComputePower(decimal baseValue, decimal exponent)
        {
            if (exponent < 0 || exponent > 64 || exponent != decimal.Truncate(exponent))
            {
                throw new ArithmeticSyntaxException(_position, "指数必须是 0 到 64 的整数");
            }

            int exponentCount = (int)exponent;
            decimal result = 1;
            for (int i = 0; i < exponentCount; i++)
            {
                result = checked(result * baseValue);
            }

            return result;
        }

        /// <summary>Parses unary minus (higher precedence than ^).</summary>
        private decimal ParseUnary()
        {
            if (PeekCharacter() == '-')
            {
                _position++;
                return checked(-ParseUnary());
            }

            return ParsePrimary();
        }

        /// <summary>Parses number or parenthesized expression (highest precedence).</summary>
        private decimal ParsePrimary()
        {
            var character = PeekCharacter();
            if (character == '(')
            {
                _position++;
                var result = ParseExpression();
                Eat(')');
                return result;
            }

            if (char.IsDigit(character) || character == '.')
            {
                return ParseNumber();
            }

            throw new ArithmeticSyntaxException(_position + 1, "期望数字");
        }

        /// <summary>Parses a decimal number literal.</summary>
        private decimal ParseNumber()
        {
            int start = _position;
            while (_position < _text.Length && char.IsDigit(_text[_position]))
            {
                _position++;
            }

            if (_position < _text.Length && _text[_position] == '.')
            {
                _position++;
                while (_position < _text.Length && char.IsDigit(_text[_position]))
                {
                    _position++;
                }
            }

            var numberText = _text.Substring(start, _position - start);
            if (!decimal.TryParse(numberText, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                throw new ArithmeticSyntaxException(start + 1, "期望数字");
            }

            return value;
        }
    }
}
