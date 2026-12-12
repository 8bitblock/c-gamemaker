#pragma once

#include <algorithm>
#include <chrono>
#include <cctype>
#include <cstddef>
#include <cstdint>
#include <exception>
#include <functional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

namespace ts::iteration {

/// Bounded pagination cursor for native adapters and collection iterators.
struct PageCursor {
    std::size_t offset = 0;
    std::size_t page_size = 64;
    std::size_t max_items = 50'000;

    constexpr void clamp(std::size_t min_page = 1, std::size_t max_page = 500, std::size_t hard_cap = 250'000) noexcept {
        if (page_size < min_page) page_size = min_page;
        if (page_size > max_page) page_size = max_page;
        if (max_items == 0) max_items = 1;
        if (max_items > hard_cap) max_items = hard_cap;
    }
};

/// Lowercases an ASCII string view for case-insensitive token matching.
inline std::string to_lower_ascii(std::string_view input) {
    std::string out;
    out.reserve(input.size());
    for (unsigned char ch : input) {
        out.push_back(static_cast<char>(std::tolower(ch)));
    }
    return out;
}

/// Space-separated multi-term filter supporting plain terms and key:value tokens (e.g. "kind:weapon sword").
class FilterQuery {
public:
    struct Term {
        std::string key;   // Empty for free-text terms.
        std::string value; // Lowercase token value.
    };

    explicit FilterQuery(std::string_view raw = {}) {
        std::size_t pos = 0;
        while (pos < raw.size()) {
            while (pos < raw.size() && std::isspace(static_cast<unsigned char>(raw[pos]))) ++pos;
            if (pos >= raw.size()) break;
            std::size_t end = pos;
            while (end < raw.size() && !std::isspace(static_cast<unsigned char>(raw[end]))) ++end;
            std::string_view token = raw.substr(pos, end - pos);
            std::size_t colon = token.find(':');
            if (colon != std::string_view::npos && colon > 0 && colon + 1 < token.size()) {
                terms_.push_back(Term{to_lower_ascii(token.substr(0, colon)), to_lower_ascii(token.substr(colon + 1))});
            } else {
                terms_.push_back(Term{{}, to_lower_ascii(token)});
            }
            pos = end;
        }
    }

    [[nodiscard]] bool empty() const noexcept { return terms_.empty(); }
    [[nodiscard]] const std::vector<Term>& terms() const noexcept { return terms_; }

    /// Matches when every plain term appears in haystack and every key:value term matches field_lookup(key).
    template <typename FieldLookup>
    [[nodiscard]] bool matches(std::string_view haystack, FieldLookup&& field_lookup) const {
        if (terms_.empty()) return true;
        const std::string lower_haystack = to_lower_ascii(haystack);
        for (const auto& term : terms_) {
            if (term.key.empty()) {
                if (lower_haystack.find(term.value) == std::string::npos) return false;
            } else {
                const std::string field = to_lower_ascii(field_lookup(term.key));
                if (field.empty() || field.find(term.value) == std::string::npos) return false;
            }
        }
        return true;
    }

    /// Convenience overload when only a single searchable text field is available.
    [[nodiscard]] bool matches(std::string_view haystack) const {
        return matches(haystack, [](std::string_view) -> std::string_view { return {}; });
    }

private:
    std::vector<Term> terms_;
};

/// Composable result container returned by native iteration and transform pipelines.
template <typename T>
struct BatchResult {
    std::vector<T> items;
    std::vector<std::string> errors;
    std::size_t processed_count = 0;

    [[nodiscard]] bool has_errors() const noexcept { return !errors.empty(); }
    [[nodiscard]] std::size_t size() const noexcept { return items.size(); }
    [[nodiscard]] bool empty() const noexcept { return items.empty(); }

    template <typename Predicate>
    [[nodiscard]] BatchResult<T> filter(Predicate&& predicate) const {
        BatchResult<T> out;
        out.errors = errors;
        out.processed_count = processed_count;
        for (const auto& item : items) {
            if (predicate(item)) out.items.push_back(item);
        }
        return out;
    }

    template <typename Transform>
    [[nodiscard]] auto map(Transform&& transform, bool continue_on_error = false) const {
        using Next = std::decay_t<decltype(transform(items.front()))>;
        BatchResult<Next> out;
        out.errors = errors;
        out.processed_count = processed_count;
        out.items.reserve(items.size());
        for (std::size_t i = 0; i < items.size(); ++i) {
            try {
                out.items.push_back(transform(items[i]));
            } catch (const std::exception& ex) {
                if (!continue_on_error) throw;
                out.errors.push_back("[" + std::to_string(i) + "] " + ex.what());
            }
        }
        return out;
    }

    template <typename Action>
    BatchResult<T>& apply(Action&& action, bool continue_on_error = false) {
        for (std::size_t i = 0; i < items.size(); ++i) {
            try {
                action(items[i], i);
            } catch (const std::exception& ex) {
                if (!continue_on_error) throw;
                errors.push_back("[" + std::to_string(i) + "] " + ex.what());
            }
        }
        return *this;
    }
};

/// Auto-paginates any (offset, count) -> std::vector<T> fetcher until exhausted or max_items is reached.
template <typename T, typename PageFetcher>
[[nodiscard]] std::vector<T> iterate_pages(PageFetcher&& fetch_page, PageCursor cursor = {}) {
    cursor.clamp();
    std::vector<T> all;
    std::size_t offset = cursor.offset;
    while (all.size() < cursor.max_items) {
        const std::size_t take = std::min(cursor.page_size, cursor.max_items - all.size());
        auto page = fetch_page(offset, take);
        if (page.empty()) break;
        const std::size_t before = all.size();
        for (auto& entry : page) {
            if (all.size() >= cursor.max_items) break;
            all.push_back(std::move(entry));
        }
        if (page.size() < take || all.size() == before) break;
        offset += page.size();
    }
    return all;
}

/// Filters and transforms any iterable container into a composable BatchResult<TResult>.
template <typename Range, typename Predicate, typename Transform>
[[nodiscard]] auto filter_and_transform(
    const Range& range,
    Predicate&& predicate,
    Transform&& transform,
    bool continue_on_error = false) {
    using Value = std::decay_t<decltype(*std::begin(range))>;
    using Out = std::decay_t<decltype(transform(std::declval<const Value&>()))>;
    BatchResult<Out> result;
    std::size_t idx = 0;
    for (const auto& entry : range) {
        ++result.processed_count;
        try {
            if (predicate(entry)) {
                result.items.push_back(transform(entry));
            }
        } catch (const std::exception& ex) {
            if (!continue_on_error) throw;
            result.errors.push_back("[" + std::to_string(idx) + "] " + ex.what());
        }
        ++idx;
    }
    return result;
}

/// Adaptive low-latency polling backoff: yields briefly for burst IPC traffic, then backs off to keep idle CPU near zero.
class AdaptiveBackoff {
public:
    constexpr void reset() noexcept { step_ = 0; }

    [[nodiscard]] constexpr std::chrono::microseconds next_delay() noexcept {
        const std::uint32_t current = step_;
        if (step_ < 16) ++step_;
        if (current < 4) return std::chrono::microseconds(0);
        if (current < 8) return std::chrono::microseconds(250);
        if (current < 12) return std::chrono::microseconds(1000);
        return std::chrono::microseconds(4000);
    }

    void pause() noexcept {
        const auto delay = next_delay();
        if (delay.count() == 0) {
            std::this_thread::yield();
        } else {
            std::this_thread::sleep_for(delay);
        }
    }

private:
    std::uint32_t step_ = 0;
};

} // namespace ts::iteration
