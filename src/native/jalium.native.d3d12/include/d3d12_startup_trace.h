#pragma once

#include <windows.h>
#include <cstdint>
#include <cstdio>
#include <string>

namespace jalium::startup_trace {

// Startup diagnostics are opt-in. Cache the environment once per module and
// use a separate append-only file so native records cannot race managed JSON.
class PreserveLastError {
public:
    PreserveLastError() noexcept : value_(GetLastError()) {}
    ~PreserveLastError() noexcept { SetLastError(value_); }
private:
    DWORD value_;
};

class State {
public:
    State() noexcept {
        PreserveLastError preserveError;
        try {
            const DWORD required = GetEnvironmentVariableW(L"JALIUM_STARTUP_TRACE_FILE", nullptr, 0);
            if (required == 0) return;
            std::wstring path(required, L'\0');
            const DWORD length = GetEnvironmentVariableW(
                L"JALIUM_STARTUP_TRACE_FILE", path.data(), required);
            if (length == 0 || length >= required) return;
            path.resize(length);
            path += L".native.log";

            LARGE_INTEGER frequency{};
            if (!QueryPerformanceFrequency(&frequency) || frequency.QuadPart <= 0) return;
            frequency_ = static_cast<uint64_t>(frequency.QuadPart);
            processId_ = GetCurrentProcessId();
            file_ = CreateFileW(path.c_str(), FILE_APPEND_DATA,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        } catch (...) {
            // Diagnostics must not change render-target initialization failures.
        }
    }

    ~State() noexcept {
        if (file_ != INVALID_HANDLE_VALUE) CloseHandle(file_);
    }

    bool Enabled() const noexcept { return file_ != INVALID_HANDLE_VALUE; }

    void Write(const char* name, int64_t start, int64_t end, DWORD threadId) noexcept {
        if (end < start) return;
        const uint64_t ticks = static_cast<uint64_t>(end - start);
        const uint64_t microseconds = ticks / frequency_ * 1'000'000ULL
            + ticks % frequency_ * 1'000'000ULL / frequency_;
        char record[384];
        const int length = std::snprintf(record, sizeof(record),
            "{\"name\":\"%s\",\"duration_us\":%llu,\"start_qpc\":%lld,"
            "\"qpc_frequency\":%llu,\"thread_id\":%lu,\"process_id\":%lu}\n",
            name, static_cast<unsigned long long>(microseconds),
            static_cast<long long>(start), static_cast<unsigned long long>(frequency_),
            static_cast<unsigned long>(threadId), static_cast<unsigned long>(processId_));
        if (length <= 0 || static_cast<size_t>(length) >= sizeof(record)) return;

        AcquireSRWLockExclusive(&writeLock_);
        DWORD written = 0;
        (void)WriteFile(file_, record, static_cast<DWORD>(length), &written, nullptr);
        ReleaseSRWLockExclusive(&writeLock_);
    }

private:
    HANDLE file_ = INVALID_HANDLE_VALUE;
    uint64_t frequency_ = 0;
    DWORD processId_ = 0;
    SRWLOCK writeLock_ = SRWLOCK_INIT;
};

inline State& GetState() noexcept {
    static State state;
    return state;
}

class Scope {
public:
    explicit Scope(const char* name, bool record = true) noexcept : name_(name) {
        if (!record) return;
        auto& state = GetState();
        if (!state.Enabled()) return;
        PreserveLastError preserveError;
        LARGE_INTEGER start{};
        if (!QueryPerformanceCounter(&start)) return;
        state_ = &state;
        start_ = start.QuadPart;
        threadId_ = GetCurrentThreadId();
    }

    ~Scope() noexcept { End(); }
    Scope(const Scope&) = delete;
    Scope& operator=(const Scope&) = delete;

    void End() noexcept {
        if (!state_) return;
        PreserveLastError preserveError;
        auto* state = state_;
        state_ = nullptr;
        LARGE_INTEGER end{};
        if (QueryPerformanceCounter(&end)) state->Write(name_, start_, end.QuadPart, threadId_);
    }

private:
    State* state_ = nullptr;
    const char* name_;
    int64_t start_ = 0;
    DWORD threadId_ = 0;
};

} // namespace jalium::startup_trace
