#pragma once

#include "ConnectorPolicy.h"
#include <json/json.h>

// Curate the existing model's JSON input/output, before typed fields, generators
// or resource resolvers see it. This is not another settings store or parser.
namespace Microsoft::Terminal::ConnectorSettings
{
    inline Json::Value Select(const Json::Value& source, std::initializer_list<const char*> keys)
    {
        Json::Value result{Json::objectValue};
        if (source.isObject())
            for (const auto key : keys)
                if (source.isMember(key)) result[key] = source[key];
        return result;
    }

    inline Json::Value Appearance(const Json::Value& source)
    {
        return Select(source, {
            "colorScheme","foreground","background","selectionBackground","cursorColor",
            "cursorShape","cursorHeight","opacity","useAcrylic",
            "backgroundImage","backgroundImageOpacity","backgroundImageStretchMode","backgroundImageAlignment",
            "experimental.retroTerminalEffect","intenseTextStyle","adjustIndistinguishableColors"
        });
    }

    inline Json::Value Profile(const Json::Value& source)
    {
        auto result = Appearance(source);
        const auto terminal = Select(source, {
            "historySize","snapOnInput","altGrAliasing","answerbackMessage","scrollbarState",
            "antialiasingMode","padding","suppressApplicationTitle","tabTitle","tabColor",
            "bellStyle","rightClickContextMenu","autoMarkPrompts","showMarksOnScrollbar",
            "icon","compatibility.input.forceVT","compatibility.allowDECRQCRA"
        });
        for (const auto& key : terminal.getMemberNames()) result[key] = terminal[key];
        if (source.isObject() && source.isMember("font"))
            result["font"] = Select(source["font"], {"face","size","weight","axes","features","builtinGlyphs","colorGlyphs","cellWidth","cellHeight"});
        if (source.isObject() && source.isMember("unfocusedAppearance"))
            result["unfocusedAppearance"] = source["unfocusedAppearance"].isNull() ? Json::Value{} : Appearance(source["unfocusedAppearance"]);
        result["commandline"] = "";
        result["startingDirectory"] = "";
        result["elevate"] = false;
        result["compatibility.reloadEnvironmentVariables"] = false;
        result["compatibility.allowOSC52"] = false;
        result["closeOnExit"] = "never";
        return result;
    }

    inline Json::Value Curate(const Json::Value& source)
    {
        if (!source.isObject()) throw winrt::hresult_invalid_argument();
        auto result = Select(source, {
            "initialRows","initialCols","wordDelimiters","copyOnSelect","focusFollowMouse",
            "experimental.scrollToZoom","experimental.scrollToChangeOpacity",
            "rendering.graphicsAPI","rendering.disablePartialInvalidation","rendering.software",
            "compatibility.textMeasurement","defaultInputScope","experimental.useBackgroundImageForWindow",
            "trimBlockSelection","experimental.detectURLs","alwaysShowTabs","newTabPosition",
            "showTerminalTitleInTitlebar","warning.confirmCloseAllTabs","theme","themes","schemes",
            "language","tabWidthMode","useAcrylicInTabRow","showTabsInTitlebar","warning.inputService",
            "copyFormatting","warning.largePaste","warning.multiLinePaste","snapToGridOnResize",
            "alwaysOnTop","tabSwitcherMode","disableAnimations","trimPaste",
            "experimental.enableColorSelection","compatibility.enableUnfocusedAcrylic","showTabsFullscreen",
            "actions","keybindings"
        });
        result["defaultProfile"] = "{976d1c7d-7a49-4e5a-9471-f818a1bb7900}";
        result["debugFeatures"] = false;
        result["compatibility.allowHeadless"] = false;
        if (!result.isMember("showTabsInTitlebar")) result["showTabsInTitlebar"] = false;
        result["safeUriSchemes"] = Json::Value{Json::arrayValue};
        result["safeUriSchemes"].append("http");
        result["safeUriSchemes"].append("https");

        const auto& profiles = source["profiles"];
        result["profiles"]["defaults"] = Profile(profiles.isObject() ? profiles["defaults"] : Json::Value{});
        auto fixed = Profile(Json::Value{});
        const auto& list = profiles.isArray() ? profiles : profiles["list"];
        if (list.isArray())
        {
            for (const auto& entry : list)
            {
                if (!entry.isObject() || !entry["guid"].isString()) continue;
                bool matches = false;
                try { matches = winrt::guid{winrt::to_hstring(entry["guid"].asString())} == ConnectorPolicy::FixedProfileGuid; }
                catch (...) {}
                if (matches) { fixed = Profile(entry); break; }
            }
        }
        fixed["guid"] = "{976d1c7d-7a49-4e5a-9471-f818a1bb7900}";
        fixed["name"] = "Connector Shell";
        fixed["hidden"] = false;
        result["profiles"]["list"] = Json::Value{Json::arrayValue};
        result["profiles"]["list"].append(std::move(fixed));
        return result;
    }
}
