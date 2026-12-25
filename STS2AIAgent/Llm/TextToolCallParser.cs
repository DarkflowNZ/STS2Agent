using System.Globalization;
using System.Text;
using System.Text.Json;

namespace STS2AIAgent.Llm;

/// <summary>
/// Recovers tool calls that an inference server leaked into <see cref="LlmCompletion.Content"/> as
/// raw model-native tool-call tags instead of populating the OpenAI <c>tool_calls</c> array.
/// </summary>
/// <remarks>
/// Gemma 4 emits <c>&lt;|tool_call&gt;call:name{key:"value"}&lt;tool_call|&gt;</c> (with unquoted
/// keys and either <c>&lt;|"|&gt;</c> or <c>"</c> string delimiters), and Qwen/Hermes servers
/// occasionally leak <c>&lt;tool_call&gt;{"name":...,"arguments":...}&lt;/tool_call&gt;</c>. When
/// the server's own parser misses a tag (e.g. a missing required argument or an unconfigured parser),
/// leaving <see cref="LlmCompletion.ToolCalls"/> empty caused the agent loop to treat the reply as
/// plain prose and fail the turn three times in a row.
/// </remarks>
internal static class TextToolCallParser
{
    private const string GemmaOpen = "<|tool_call>";
    private const string GemmaClose = "<tool_call|>";
    private const string GemmaQuote = "<|\"|>";
    private const string XmlOpen = "<tool_call>";
    private const string XmlClose = "</tool_call>";
    private const int MaxNestingDepth = 32;

    public static LlmCompletion Apply(LlmCompletion completion)
    {
        if (completion.ToolCalls.Count > 0 || string.IsNullOrWhiteSpace(completion.Content))
        {
            return completion;
        }

        if (!TryParse(completion.Content, out var calls, out var remainingContent))
        {
            return completion;
        }

        return new LlmCompletion
        {
            Content = remainingContent,
            Reasoning = completion.Reasoning,
            ToolCalls = calls,
            FinishReason = completion.FinishReason,
            Usage = completion.Usage
        };
    }

    public static bool TryParse(
        string? content,
        out IReadOnlyList<LlmToolCall> toolCalls,
        out string? remainingContent)
    {
        toolCalls = Array.Empty<LlmToolCall>();
        remainingContent = content;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var hasGemma = content.Contains(GemmaOpen, StringComparison.Ordinal);
        var hasXml = content.Contains(XmlOpen, StringComparison.Ordinal);
        if (!hasGemma && !hasXml)
        {
            return false;
        }

        var extracted = new List<LlmToolCall>();
        var remainder = new StringBuilder(content.Length);
        var cursor = 0;
        var noMoreGemmaClose = false;
        var noMoreXmlClose = false;

        while (cursor < content.Length)
        {
            var nextGemma = hasGemma && !noMoreGemmaClose ? content.IndexOf(GemmaOpen, cursor, StringComparison.Ordinal) : -1;
            var nextXml = hasXml && !noMoreXmlClose ? content.IndexOf(XmlOpen, cursor, StringComparison.Ordinal) : -1;
            if (nextGemma < 0 && nextXml < 0)
            {
                remainder.Append(content, cursor, content.Length - cursor);
                break;
            }

            var isGemma = nextGemma >= 0 && (nextXml < 0 || nextGemma <= nextXml);
            var openIndex = isGemma ? nextGemma : nextXml;
            var openTag = isGemma ? GemmaOpen : XmlOpen;
            var closeTag = isGemma ? GemmaClose : XmlClose;

            remainder.Append(content, cursor, openIndex - cursor);
            var bodyStart = openIndex + openTag.Length;
            if (isGemma)
            {
                if (content.IndexOf(GemmaClose, bodyStart, StringComparison.Ordinal) < 0)
                {
                    noMoreGemmaClose = true;
                    remainder.Append(content, openIndex, openTag.Length);
                    cursor = bodyStart;
                    continue;
                }

                if (TryParseGemmaAt(content, bodyStart, extracted.Count + 1, out var gemmaCall, out var endIndex) &&
                    gemmaCall != null)
                {
                    extracted.Add(gemmaCall);
                    cursor = endIndex;
                    continue;
                }

                var nextOpen = FindNextOpenTag(content, bodyStart, hasGemma && !noMoreGemmaClose, hasXml && !noMoreXmlClose);
                if (nextOpen >= 0)
                {
                    remainder.Append(content, openIndex, nextOpen - openIndex);
                    cursor = nextOpen;
                    continue;
                }

                var gemmaClose = content.IndexOf(GemmaClose, bodyStart, StringComparison.Ordinal);
                if (gemmaClose < 0)
                {
                    noMoreGemmaClose = true;
                    remainder.Append(content, openIndex, content.Length - openIndex);
                    break;
                }

                remainder.Append(content, openIndex, gemmaClose + GemmaClose.Length - openIndex);
                cursor = gemmaClose + GemmaClose.Length;
                continue;
            }

            var closeIndex = content.IndexOf(closeTag, bodyStart, StringComparison.Ordinal);
            if (closeIndex < 0)
            {
                noMoreXmlClose = true;
                var nextOpen = FindNextOpenTag(content, bodyStart, hasGemma && !noMoreGemmaClose, false);
                if (nextOpen >= 0)
                {
                    remainder.Append(content, openIndex, nextOpen - openIndex);
                    cursor = nextOpen;
                    continue;
                }

                remainder.Append(content, openIndex, content.Length - openIndex);
                break;
            }

            var body = content[bodyStart..closeIndex];
            if (TryParseXmlBody(body, extracted.Count + 1, out var call) && call != null)
            {
                extracted.Add(call);
                cursor = closeIndex + closeTag.Length;
            }
            else
            {
                var nextOpen = FindNextOpenTag(content, bodyStart, hasGemma && !noMoreGemmaClose, hasXml && !noMoreXmlClose);
                if (nextOpen >= 0 && nextOpen < closeIndex)
                {
                    remainder.Append(content, openIndex, nextOpen - openIndex);
                    cursor = nextOpen;
                }
                else
                {
                    remainder.Append(content, openIndex, closeIndex + closeTag.Length - openIndex);
                    cursor = closeIndex + closeTag.Length;
                }
            }
        }

        if (extracted.Count == 0)
        {
            return false;
        }

        toolCalls = extracted;
        var trimmed = remainder.ToString().Trim();
        remainingContent = trimmed.Length == 0 ? null : trimmed;
        return true;
    }

    private static bool TryParseXmlBody(string body, int position, out LlmToolCall? call)
    {
        call = null;
        var trimmed = body.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var name = nameElement.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            string argsJson = "{}";
            if (root.TryGetProperty("arguments", out var argsElement) ||
                root.TryGetProperty("parameters", out argsElement))
            {
                if (argsElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    argsJson = argsElement.GetRawText();
                }
                else if (argsElement.ValueKind == JsonValueKind.String)
                {
                    var raw = argsElement.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        using var check = JsonDocument.Parse(raw);
                        argsJson = check.RootElement.GetRawText();
                    }
                }
                else if (argsElement.ValueKind != JsonValueKind.Null)
                {
                    return false;
                }
            }

            call = new LlmToolCall
            {
                Id = $"call_{position}",
                Name = name,
                ArgumentsJson = argsJson
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int FindNextOpenTag(string content, int startIndex, bool hasGemma, bool hasXml)
    {
        var nextGemma = hasGemma ? content.IndexOf(GemmaOpen, startIndex, StringComparison.Ordinal) : -1;
        var nextXml = hasXml ? content.IndexOf(XmlOpen, startIndex, StringComparison.Ordinal) : -1;
        if (nextGemma < 0)
        {
            return nextXml;
        }

        if (nextXml < 0)
        {
            return nextGemma;
        }

        return Math.Min(nextGemma, nextXml);
    }

    private static bool TryParseGemmaAt(
        string content,
        int bodyStart,
        int position,
        out LlmToolCall? call,
        out int endIndex)
    {
        call = null;
        endIndex = bodyStart;
        var reader = new GemmaReader(content, bodyStart);
        reader.SkipWhitespace();
        if (!reader.TryConsumePrefix("call:"))
        {
            return false;
        }

        reader.SkipWhitespace();
        var name = reader.ReadIdentifier();
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        reader.SkipWhitespace();
        string argsJson;
        if (reader.TryConsumePrefix(GemmaClose))
        {
            argsJson = "{}";
            call = new LlmToolCall
            {
                Id = $"call_{position}",
                Name = name,
                ArgumentsJson = argsJson
            };
            endIndex = reader.Position;
            return true;
        }

        if (reader.IsAtEnd || reader.Peek() != '{')
        {
            return false;
        }

        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                if (!reader.TryWriteObject(writer))
                {
                    return false;
                }
            }

            reader.SkipWhitespace();
            if (!reader.TryConsumePrefix(GemmaClose))
            {
                return false;
            }

            argsJson = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }

        call = new LlmToolCall
        {
            Id = $"call_{position}",
            Name = name,
            ArgumentsJson = argsJson
        };
        endIndex = reader.Position;
        return true;
    }

    private ref struct GemmaReader
    {
        private readonly string _text;
        private int _pos;
        private int _depth;

        public GemmaReader(string text, int startPos = 0)
        {
            _text = text;
            _pos = startPos;
            _depth = 0;
        }

        public int Position => _pos;

        public bool IsAtEnd => _pos >= _text.Length;

        public char Peek() => _text[_pos];

        public void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
            {
                _pos++;
            }
        }

        public bool TryConsumePrefix(string prefix)
        {
            if (_text.AsSpan(_pos).StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
            {
                _pos += prefix.Length;
                return true;
            }

            return false;
        }

        public string ReadIdentifier()
        {
            var start = _pos;
            while (_pos < _text.Length)
            {
                var ch = _text[_pos];
                var valid = _pos == start
                    ? char.IsLetter(ch) || ch == '_'
                    : char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.';
                if (!valid)
                {
                    break;
                }

                _pos++;
            }

            return _text[start.._pos];
        }

        public bool TryWriteObject(Utf8JsonWriter writer)
        {
            if (++_depth > MaxNestingDepth)
            {
                _depth--;
                return false;
            }

            try
            {
                return TryWriteObjectCore(writer);
            }
            finally
            {
                _depth--;
            }
        }

        private bool TryWriteObjectCore(Utf8JsonWriter writer)
        {
            if (IsAtEnd || _text[_pos] != '{')
            {
                return false;
            }

            _pos++;
            writer.WriteStartObject();
            SkipWhitespace();

            while (!IsAtEnd && _text[_pos] != '}')
            {
                if (!TryReadKey(out var key))
                {
                    return false;
                }

                SkipWhitespace();
                if (IsAtEnd || _text[_pos] != ':')
                {
                    return false;
                }

                _pos++;
                SkipWhitespace();
                writer.WritePropertyName(key);
                if (!TryWriteValue(writer))
                {
                    return false;
                }

                SkipWhitespace();
                if (IsAtEnd)
                {
                    return false;
                }

                if (_text[_pos] == ',')
                {
                    _pos++;
                    SkipWhitespace();
                    continue;
                }

                if (_text[_pos] == '}')
                {
                    break;
                }

                return false;
            }

            if (IsAtEnd || _text[_pos] != '}')
            {
                return false;
            }

            _pos++;
            writer.WriteEndObject();
            return true;
        }

        private bool TryReadKey(out string key)
        {
            key = string.Empty;
            if (IsAtEnd)
            {
                return false;
            }

            if (TryConsumePrefix(GemmaQuote))
            {
                return TryReadGemmaQuotedTail(out key);
            }

            if (_text[_pos] is '"' or '\'')
            {
                return TryReadQuotedString(_text[_pos], out key);
            }

            key = ReadIdentifier();
            return key.Length > 0;
        }

        private bool TryWriteValue(Utf8JsonWriter writer)
        {
            if (IsAtEnd)
            {
                return false;
            }

            if (TryConsumePrefix(GemmaQuote))
            {
                if (!TryReadGemmaQuotedTail(out var gemmaText))
                {
                    return false;
                }

                writer.WriteStringValue(gemmaText);
                return true;
            }

            var ch = _text[_pos];
            if (ch == '{')
            {
                return TryWriteObject(writer);
            }

            if (ch == '[')
            {
                return TryWriteArray(writer);
            }

            if (ch is '"' or '\'')
            {
                if (!TryReadQuotedString(ch, out var text))
                {
                    return false;
                }

                writer.WriteStringValue(text);
                return true;
            }

            if (ch == '-' || char.IsDigit(ch))
            {
                return TryWriteNumber(writer);
            }

            if (TryConsumeKeyword("true"))
            {
                writer.WriteBooleanValue(true);
                return true;
            }

            if (TryConsumeKeyword("false"))
            {
                writer.WriteBooleanValue(false);
                return true;
            }

            if (TryConsumeKeyword("null"))
            {
                writer.WriteNullValue();
                return true;
            }

            return false;
        }

        private bool TryWriteArray(Utf8JsonWriter writer)
        {
            if (++_depth > MaxNestingDepth)
            {
                _depth--;
                return false;
            }

            try
            {
                return TryWriteArrayCore(writer);
            }
            finally
            {
                _depth--;
            }
        }

        private bool TryWriteArrayCore(Utf8JsonWriter writer)
        {
            _pos++;
            writer.WriteStartArray();
            SkipWhitespace();

            while (!IsAtEnd && _text[_pos] != ']')
            {
                if (!TryWriteValue(writer))
                {
                    return false;
                }

                SkipWhitespace();
                if (IsAtEnd)
                {
                    return false;
                }

                if (_text[_pos] == ',')
                {
                    _pos++;
                    SkipWhitespace();
                    continue;
                }

                if (_text[_pos] == ']')
                {
                    break;
                }

                return false;
            }

            if (IsAtEnd || _text[_pos] != ']')
            {
                return false;
            }

            _pos++;
            writer.WriteEndArray();
            return true;
        }

        private bool TryReadGemmaQuotedTail(out string value)
        {
            var end = _text.IndexOf(GemmaQuote, _pos, StringComparison.Ordinal);
            if (end < 0)
            {
                value = string.Empty;
                return false;
            }

            value = _text[_pos..end];
            _pos = end + GemmaQuote.Length;
            return true;
        }

        private bool TryReadQuotedString(char quote, out string value)
        {
            _pos++;
            var sb = new StringBuilder();
            while (!IsAtEnd)
            {
                var ch = _text[_pos++];
                if (ch == quote)
                {
                    value = sb.ToString();
                    return true;
                }

                if (ch != '\\')
                {
                    sb.Append(ch);
                    continue;
                }

                if (IsAtEnd)
                {
                    value = string.Empty;
                    return false;
                }

                var escaped = _text[_pos++];
                switch (escaped)
                {
                    case '"': sb.Append('"'); break;
                    case '\'': sb.Append('\''); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_pos + 4 > _text.Length ||
                            !ushort.TryParse(_text.AsSpan(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codeUnit))
                        {
                            value = string.Empty;
                            return false;
                        }

                        var decoded = (char)codeUnit;
                        if (char.IsHighSurrogate(decoded))
                        {
                            if (_pos + 10 <= _text.Length && _text[_pos + 4] == '\\' && _text[_pos + 5] == 'u'
                                && ushort.TryParse(_text.AsSpan(_pos + 6, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lowUnit)
                                && char.IsLowSurrogate((char)lowUnit))
                            {
                                sb.Append(decoded);
                                sb.Append((char)lowUnit);
                                _pos += 10;
                                break;
                            }
                            sb.Append('\uFFFD');
                            _pos += 4;
                            break;
                        }
                        if (char.IsLowSurrogate(decoded))
                        {
                            sb.Append('\uFFFD');
                            _pos += 4;
                            break;
                        }

                        sb.Append(decoded);
                        _pos += 4;
                        break;
                    default:
                        sb.Append(escaped);
                        break;
                }
            }

            value = string.Empty;
            return false;
        }

        private bool TryWriteNumber(Utf8JsonWriter writer)
        {
            var start = _pos;
            if (_text[_pos] == '-')
            {
                _pos++;
            }

            var digitsStart = _pos;
            while (!IsAtEnd && char.IsDigit(_text[_pos]))
            {
                _pos++;
            }

            if (_pos == digitsStart)
            {
                return false;
            }

            var isFloat = false;
            if (!IsAtEnd && _text[_pos] == '.')
            {
                isFloat = true;
                _pos++;
                var fracStart = _pos;
                while (!IsAtEnd && char.IsDigit(_text[_pos]))
                {
                    _pos++;
                }

                if (_pos == fracStart)
                {
                    return false;
                }
            }

            if (!IsAtEnd && _text[_pos] is 'e' or 'E')
            {
                isFloat = true;
                _pos++;
                if (!IsAtEnd && _text[_pos] is '+' or '-')
                {
                    _pos++;
                }

                var expStart = _pos;
                while (!IsAtEnd && char.IsDigit(_text[_pos]))
                {
                    _pos++;
                }

                if (_pos == expStart)
                {
                    return false;
                }
            }

            var raw = _text[start.._pos];
            if (!isFloat && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            {
                writer.WriteNumberValue(integer);
                return true;
            }

            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
            {
                writer.WriteNumberValue(number);
                return true;
            }

            return false;
        }

        private bool TryConsumeKeyword(string keyword)
        {
            if (!_text.AsSpan(_pos).StartsWith(keyword.AsSpan(), StringComparison.Ordinal))
            {
                return false;
            }

            var after = _pos + keyword.Length;
            if (after < _text.Length && (char.IsLetterOrDigit(_text[after]) || _text[after] == '_'))
            {
                return false;
            }

            _pos = after;
            return true;
        }
    }
}
