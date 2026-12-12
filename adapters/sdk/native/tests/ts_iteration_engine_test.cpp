#include "../ts_iteration_engine.hpp"

#include <cassert>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

struct GameItem {
    int id;
    std::string kind;
    std::string name;
    int value;
};

int main() {
    using namespace ts::iteration;

    // 1. Auto-pagination collects across multiple pages and stops cleanly on short page
    std::vector<GameItem> catalog;
    for (int i = 0; i < 135; ++i) {
        catalog.push_back(GameItem{
            i + 1,
            (i % 3 == 0) ? "Weapon" : (i % 3 == 1 ? "Armor" : "Potion"),
            "Item_" + std::to_string(i + 1),
            (i + 1) * 10
        });
    }

    int pageCalls = 0;
    auto paged = iterate_pages<GameItem>(
        [&](std::size_t offset, std::size_t count) {
            ++pageCalls;
            std::vector<GameItem> page;
            for (std::size_t i = offset; i < catalog.size() && page.size() < count; ++i) {
                page.push_back(catalog[i]);
            }
            return page;
        },
        PageCursor{0, 50, 500});
    assert(paged.size() == 135);
    assert(pageCalls == 3);

    // 2. Respect max_items cap
    auto capped = iterate_pages<GameItem>(
        [&](std::size_t offset, std::size_t count) {
            std::vector<GameItem> page;
            for (std::size_t i = offset; i < catalog.size() && page.size() < count; ++i) {
                page.push_back(catalog[i]);
            }
            return page;
        },
        PageCursor{10, 25, 40});
    assert(capped.size() == 40);
    assert(capped.front().id == 11);
    assert(capped.back().id == 50);

    // 3. Multi-term & key:value FilterQuery
    FilterQuery query("kind:weapon item_1");
    auto matched = filter_and_transform(
        paged,
        [&](const GameItem& item) {
            return query.matches(item.name, [&](std::string_view key) -> std::string_view {
                if (key == "kind") return item.kind;
                return {};
            });
        },
        [](const GameItem& item) { return item.name + ":" + std::to_string(item.value); });

    assert(matched.processed_count == 135);
    assert(!matched.has_errors());
    assert(!matched.empty());
    // Item_1 (id=1, index 0 -> Weapon), Item_10 (id=10, index 9 -> Weapon), etc.
    assert(matched.items.front() == "Item_1:10");

    // 4. Composable BatchResult chaining with continue_on_error
    auto chained = filter_and_transform(
        paged,
        [](const GameItem& item) { return item.id <= 5; },
        [](const GameItem& item) {
            if (item.id == 3) throw std::runtime_error("locked slot");
            return item.value;
        },
        /*continue_on_error=*/true)
        .filter([](int v) { return v >= 20; })
        .map([](int v) { return v * 2; });

    assert(chained.has_errors());
    assert(chained.errors.size() == 1);
    // ids 1..5 -> values 10, 20, [err], 40, 50 -> filter >= 20 -> 20, 40, 50 -> *2 -> 40, 80, 100
    assert(chained.size() == 3);
    assert(chained.items[0] == 40 && chained.items[1] == 80 && chained.items[2] == 100);

    int sum = 0;
    chained.apply([&](int v, std::size_t) { sum += v; });
    assert(sum == 220);

    // 5. AdaptiveBackoff progression and reset
    AdaptiveBackoff backoff;
    assert(backoff.next_delay().count() == 0);
    assert(backoff.next_delay().count() == 0);
    assert(backoff.next_delay().count() == 0);
    assert(backoff.next_delay().count() == 0);
    assert(backoff.next_delay().count() == 250);
    for (int i = 0; i < 3; ++i) (void)backoff.next_delay();
    assert(backoff.next_delay().count() == 1000);
    for (int i = 0; i < 3; ++i) (void)backoff.next_delay();
    assert(backoff.next_delay().count() == 4000);
    backoff.reset();
    assert(backoff.next_delay().count() == 0);

    std::cout << "ts_iteration_engine_test: all assertions passed.\n";
    return 0;
}
