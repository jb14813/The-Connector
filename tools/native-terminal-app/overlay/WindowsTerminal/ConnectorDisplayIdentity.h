#pragma once
#include <stdexcept>
#include <string>
#include <string_view>

namespace Connector::Bootstrap
{
    // AppHost uses this for both initial and subsequent native caption updates.
    inline std::wstring ComposeCaption(const std::wstring_view label, const bool showTitle, const std::wstring_view title)
    {
        return showTitle && !title.empty() ?
            std::wstring{ label } + L" — " + std::wstring{ title } : std::wstring{ label };
    }

    // Display-only canonical UTF-16 token. Never consulted by parent/pipe trust.
    inline std::wstring ParseDisplayToken(const std::wstring_view token)
    {
        const auto reject = [] { throw std::invalid_argument("Invalid Connector display token."); };
        if (token.empty() || token.size() > 620 || token.size() % 4) reject();
        std::wstring result;
        result.reserve(token.size() / 4);
        for (size_t at = 0; at < token.size(); at += 4)
        {
            unsigned unit = 0;
            for (size_t digit = 0; digit < 4; ++digit)
            {
                const auto c = token[at + digit];
                unsigned value = 0;
                if (c >= L'0' && c <= L'9') value = c - L'0';
                else if (c >= L'A' && c <= L'F') value = c - L'A' + 10;
                else reject();
                unit = (unit << 4) | value;
            }
            if (unit <= 0x1f || (unit >= 0x7f && unit <= 0x9f) || unit == 0x61c ||
                (unit >= 0x200b && unit <= 0x200f) || (unit >= 0x2028 && unit <= 0x202e) ||
                unit == 0x2060 || (unit >= 0x2066 && unit <= 0x2069) || unit == 0xfeff) reject();
            result.push_back(static_cast<wchar_t>(unit));
        }
        for (size_t at = 0; at < result.size(); ++at)
        {
            if (result[at] >= 0xd800 && result[at] <= 0xdbff)
            {
                if (++at == result.size() || result[at] < 0xdc00 || result[at] > 0xdfff) reject();
            }
            else if (result[at] >= 0xdc00 && result[at] <= 0xdfff) reject();
        }
        return result;
    }
}
