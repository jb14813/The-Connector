#pragma once
#include <cstdlib>
#include <new>

// NON-SHIPPED source-linked peer only. One failure on the calling thread;
// background pipe/consumer allocations and all subsequent allocations are normal.
namespace FixtureAllocation
{
    inline thread_local int Remaining = -1;
    inline thread_local bool Refused = false;
    inline thread_local size_t Sizes[16]{};
    inline thread_local size_t Count = 0;
    inline void Arm(int ordinal) noexcept { Remaining = ordinal; Refused = false; Count = 0; }
    inline void Disarm() noexcept { Remaining = -1; }
}

void* operator new(size_t size)
{
    if (FixtureAllocation::Remaining >= 0 && FixtureAllocation::Count < 16)
        FixtureAllocation::Sizes[FixtureAllocation::Count++] = size;
    if (FixtureAllocation::Remaining == 0)
    {
        FixtureAllocation::Disarm();
        FixtureAllocation::Refused = true;
        throw std::bad_alloc{};
    }
    if (FixtureAllocation::Remaining > 0) --FixtureAllocation::Remaining;
    if (auto result = std::malloc(size ? size : 1)) return result;
    throw std::bad_alloc{};
}
void operator delete(void* value) noexcept { std::free(value); }
void operator delete(void* value, size_t) noexcept { std::free(value); }
void* operator new[](size_t size) { return ::operator new(size); }
void operator delete[](void* value) noexcept { std::free(value); }
void operator delete[](void* value, size_t) noexcept { std::free(value); }
