#include "libfilezilla/uri.hpp"
#include "libfilezilla/encode.hpp"

namespace fz {

query_string::query_string(std::string_view const& raw, bool plus_is_space)
{
	set(raw, plus_is_space);
}

query_string::query_string(std::pair<std::string, std::string> const& segment)
{
	segments_[segment.first] = segment.second;
}

query_string::query_string(std::initializer_list<std::pair<std::string, std::string>> const& segments)
{
	for (auto const& segment : segments) {
		if (!segment.first.empty()) {
			segments_[segment.first] = segment.second;
		}
	}
}

bool query_string::set(std::string_view const& raw, bool plus_is_space)
{
	segments_.clear();

	auto const tokens = strtok_view(raw, "&");
	for (auto const& token : tokens) {
		size_t pos = token.find('=');
		if (!pos) {
			segments_.clear();
			return false;
		}

		std::string key = percent_decode_s(token.substr(0, pos), false, plus_is_space);
		if (key.empty()) {
			segments_.clear();
			return false;
		}
		std::string value;
		if (pos != std::string::npos) {
			value = percent_decode_s(token.substr(pos + 1), false, plus_is_space);
			if (value.empty() && pos + 1 != token.size()) {
				segments_.clear();
				return false;
			}
		}
		segments_[key] = value;
	}

	return true;
}

std::string& query_string::operator[](std::string const& key)
{
	return segments_[key];
}

void query_string::remove(std::string const& key)
{
	auto it = segments_.find(key);
	if (it != segments_.end()) {
		segments_.erase(key);
	}
}

std::string query_string::to_string(bool encode_slashes) const
{
	std::string ret;
	if (!segments_.empty()) {
		for (auto const& segment : segments_) {
			ret += percent_encode(segment.first, !encode_slashes);
			ret += '=';
			ret += percent_encode(segment.second, !encode_slashes);
			ret += '&';
		}
		ret.pop_back();
	}
	return ret;
}

}
