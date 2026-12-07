#pragma once
#include <cctype>
#include <cstdint>
#include <cstdlib>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

// Minimal JSON for the helper wire protocol. Requests are bounded to 64 KiB by
// the transport; numbers keep their source text so 64-bit ticks stay exact.
namespace json {
enum class Kind { Null, Bool, Number, String, Array, Object };

struct Value
{
    Kind kind = Kind::Null;
    bool boolean = false;
    std::string text;
    std::vector<Value> items;
    std::vector<std::pair<std::string, Value>> members;

    // System.Text.Json's web defaults bind property names case-insensitively.
    const Value* Find(std::string_view name) const
    {
        if (kind != Kind::Object) return nullptr;
        for (const auto& member : members) if (member.first == name) return &member.second;
        for (const auto& member : members)
        {
            if (member.first.size() != name.size()) continue;
            bool same = true;
            for (size_t i = 0; i < name.size() && same; ++i)
                same = (member.first[i] | 0x20) == (name[i] | 0x20);
            if (same) return &member.second;
        }
        return nullptr;
    }
};

class Parser
{
    std::string_view input;
    size_t position = 0;
    int depth = 0;

    [[noreturn]] void Fail(const char* message) const { throw std::runtime_error(std::string("Invalid runtime JSON: ") + message); }
    void Skip() { while (position < input.size() && (input[position] == ' ' || input[position] == '\t' || input[position] == '\r' || input[position] == '\n')) ++position; }
    bool Consume(char expected) { Skip(); if (position < input.size() && input[position] == expected) { ++position; return true; } return false; }
    void Expect(char expected) { if (!Consume(expected)) Fail("unexpected token"); }
    bool Literal(std::string_view word) { if (input.substr(position, word.size()) != word) return false; position += word.size(); return true; }
    static void AppendUtf8(std::string& output, uint32_t code)
    {
        if (code < 0x80) output += static_cast<char>(code);
        else if (code < 0x800) { output += static_cast<char>(0xC0 | (code >> 6)); output += static_cast<char>(0x80 | (code & 0x3F)); }
        else if (code < 0x10000) { output += static_cast<char>(0xE0 | (code >> 12)); output += static_cast<char>(0x80 | ((code >> 6) & 0x3F)); output += static_cast<char>(0x80 | (code & 0x3F)); }
        else { output += static_cast<char>(0xF0 | (code >> 18)); output += static_cast<char>(0x80 | ((code >> 12) & 0x3F)); output += static_cast<char>(0x80 | ((code >> 6) & 0x3F)); output += static_cast<char>(0x80 | (code & 0x3F)); }
    }
    uint32_t Hex4()
    {
        if (position + 4 > input.size()) Fail("short unicode escape");
        uint32_t value = 0;
        for (int i = 0; i < 4; ++i)
        {
            char c = input[position++]; value <<= 4;
            if (c >= '0' && c <= '9') value |= static_cast<uint32_t>(c - '0');
            else if (c >= 'a' && c <= 'f') value |= static_cast<uint32_t>(c - 'a' + 10);
            else if (c >= 'A' && c <= 'F') value |= static_cast<uint32_t>(c - 'A' + 10);
            else Fail("invalid unicode escape");
        }
        return value;
    }
    std::string String()
    {
        Expect('"');
        std::string output;
        while (true)
        {
            if (position >= input.size()) Fail("unterminated string");
            char c = input[position++];
            if (c == '"') return output;
            if (static_cast<unsigned char>(c) < 0x20) Fail("control character in string");
            if (c != '\\') { output += c; continue; }
            if (position >= input.size()) Fail("unterminated escape");
            char escape = input[position++];
            switch (escape)
            {
            case '"': output += '"'; break; case '\\': output += '\\'; break; case '/': output += '/'; break;
            case 'b': output += '\b'; break; case 'f': output += '\f'; break; case 'n': output += '\n'; break;
            case 'r': output += '\r'; break; case 't': output += '\t'; break;
            case 'u':
            {
                uint32_t code = Hex4();
                if (code >= 0xD800 && code <= 0xDBFF)
                {
                    if (!Literal("\\u")) Fail("unpaired surrogate");
                    uint32_t low = Hex4();
                    if (low < 0xDC00 || low > 0xDFFF) Fail("invalid surrogate pair");
                    code = 0x10000 + ((code - 0xD800) << 10) + (low - 0xDC00);
                }
                else if (code >= 0xDC00 && code <= 0xDFFF) Fail("unpaired surrogate");
                AppendUtf8(output, code); break;
            }
            default: Fail("invalid escape");
            }
        }
    }
    Value Parse()
    {
        if (++depth > 64) Fail("nesting is too deep");
        Skip();
        if (position >= input.size()) Fail("unexpected end");
        Value value;
        char c = input[position];
        if (c == '{')
        {
            value.kind = Kind::Object; ++position;
            if (!Consume('}'))
            {
                do
                {
                    Skip(); std::string name = String(); Expect(':');
                    value.members.emplace_back(std::move(name), Parse());
                } while (Consume(','));
                Expect('}');
            }
        }
        else if (c == '[')
        {
            value.kind = Kind::Array; ++position;
            if (!Consume(']')) { do value.items.push_back(Parse()); while (Consume(',')); Expect(']'); }
        }
        else if (c == '"') { value.kind = Kind::String; value.text = String(); }
        else if (Literal("true")) { value.kind = Kind::Bool; value.boolean = true; }
        else if (Literal("false")) { value.kind = Kind::Bool; value.boolean = false; }
        else if (Literal("null")) value.kind = Kind::Null;
        else
        {
            size_t start = position;
            if (input[position] == '-') ++position;
            while (position < input.size() && (std::isdigit(static_cast<unsigned char>(input[position])) || input[position] == '.' || input[position] == 'e' || input[position] == 'E' || input[position] == '+' || input[position] == '-')) ++position;
            if (position == start) Fail("unexpected character");
            value.kind = Kind::Number; value.text = std::string(input.substr(start, position - start));
        }
        --depth;
        return value;
    }
public:
    explicit Parser(std::string_view text) : input(text) {}
    Value Document() { Value value = Parse(); Skip(); if (position != input.size()) Fail("trailing data"); return value; }
};

inline Value Parse(std::string_view text) { return Parser(text).Document(); }

inline void AppendString(std::string& output, std::string_view value)
{
    static const char* digits = "0123456789abcdef";
    output += '"';
    for (unsigned char c : value)
    {
        switch (c)
        {
        case '"': output += "\\\""; break; case '\\': output += "\\\\"; break;
        case '\n': output += "\\n"; break; case '\r': output += "\\r"; break; case '\t': output += "\\t"; break;
        default:
            if (c < 0x20) { output += "\\u00"; output += digits[c >> 4]; output += digits[c & 15]; }
            else output += static_cast<char>(c);
        }
    }
    output += '"';
}
}
