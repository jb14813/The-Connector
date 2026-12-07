#include "fzconnector.h"
#include "bookmarks_store.h"
#include "Options.h"

#include <libfilezilla/string.hpp>

#ifdef HAVE_LIBPUGIXML
#include <pugixml.hpp>
#else
#include "../pugixml/pugixml.hpp"
#endif

namespace {

interfaceOptions OptionKeyFor(CBookmarksStore::Kind kind)
{
	return kind == CBookmarksStore::Kind::Local
		? OPTION_LOCAL_BOOKMARKS
		: OPTION_REMOTE_BOOKMARKS;
}

} // namespace

CBookmarksStore::CBookmarksStore(Kind kind, COptions& options)
	: kind_(kind)
	, options_(options)
{
	Load();
}

size_t CBookmarksStore::Add(std::wstring name, std::wstring path)
{
	if (name.empty() || path.empty()) {
		return npos;
	}
	if (bookmarks_.size() >= kMaxBookmarks) {
		return npos;
	}
	// Reject duplicate paths. Re-adding a path is treated as "already have
	// this bookmark" — the UI should give focus to the existing entry
	// rather than inserting a second one.
	if (HasPath(path)) {
		return npos;
	}

	Bookmark bm;
	bm.name = std::move(name);
	bm.path = std::move(path);
	bookmarks_.push_back(std::move(bm));
	Save();
	return bookmarks_.size() - 1;
}

void CBookmarksStore::Remove(size_t idx)
{
	if (idx >= bookmarks_.size()) {
		return;
	}
	bookmarks_.erase(bookmarks_.begin() + idx);
	Save();
}

void CBookmarksStore::Rename(size_t idx, std::wstring name)
{
	if (idx >= bookmarks_.size() || name.empty()) {
		return;
	}
	bookmarks_[idx].name = std::move(name);
	Save();
}

size_t CBookmarksStore::MoveUp(size_t idx)
{
	if (idx == 0 || idx >= bookmarks_.size()) {
		return idx;
	}
	std::swap(bookmarks_[idx], bookmarks_[idx - 1]);
	Save();
	return idx - 1;
}

size_t CBookmarksStore::MoveDown(size_t idx)
{
	if (idx + 1 >= bookmarks_.size()) {
		return idx;
	}
	std::swap(bookmarks_[idx], bookmarks_[idx + 1]);
	Save();
	return idx + 1;
}

bool CBookmarksStore::HasPath(std::wstring const& path) const
{
	for (auto const& b : bookmarks_) {
		if (b.path == path) {
			return true;
		}
	}
	return false;
}

void CBookmarksStore::Load()
{
	bookmarks_.clear();

	auto xml = options_.get_xml(OptionKeyFor(kind_));
	if (!xml) {
		return;
	}

	auto root = xml.child("Bookmarks");
	if (!root) {
		return;
	}

	for (auto bookmark_node = root.child("B"); bookmark_node; bookmark_node = bookmark_node.next_sibling("B")) {
		std::string const name_utf8 = bookmark_node.attribute("name").as_string();
		std::string const path_utf8 = bookmark_node.attribute("path").as_string();
		if (name_utf8.empty() || path_utf8.empty()) {
			continue;
		}
		Bookmark bm;
		bm.name = fz::to_wstring_from_utf8(name_utf8);
		bm.path = fz::to_wstring_from_utf8(path_utf8);
		bookmarks_.push_back(std::move(bm));
		if (bookmarks_.size() >= kMaxBookmarks) {
			break;
		}
	}
}

void CBookmarksStore::Save()
{
	pugi::xml_document xml;
	auto root = xml.append_child("Bookmarks");
	for (auto const& bm : bookmarks_) {
		auto b = root.append_child("B");
		b.append_attribute("name").set_value(fz::to_utf8(bm.name).c_str());
		b.append_attribute("path").set_value(fz::to_utf8(bm.path).c_str());
	}
	options_.set(OptionKeyFor(kind_), xml);
}
