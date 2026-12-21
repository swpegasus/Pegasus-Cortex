// Review fixture only. It launches the embedded no-effect NSIS fixture with
// the production stage/resource/child primitives. Never use as an installer.
#include "../native/ProtectedStage.h"
#include "../native/ResourceFile.h"
#include "../native/ChildLaunch.h"
#include "BootstrapIdentity.generated.h"
#include <windows.h>
#include <bcrypt.h>
#include <array>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
struct Handle {
    HANDLE value{};
    void close() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); value = nullptr; }
    ~Handle() { close(); }
};
[[noreturn]] void fail() { throw std::runtime_error("fixture observation failed"); }
struct Snapshot { FILE_ID_INFO id{}; std::array<unsigned char, 32> hash{}; std::wstring finalPath; };

Snapshot observe(HANDLE file) {
    if (!file || file == INVALID_HANDLE_VALUE || GetFileType(file) != FILE_TYPE_DISK) fail();
    Snapshot s{};
    FILE_ATTRIBUTE_TAG_INFO attributes{};
    if (!GetFileInformationByHandleEx(file, FileAttributeTagInfo, &attributes, sizeof attributes) ||
        (attributes.FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
        !GetFileInformationByHandleEx(file, FileIdInfo, &s.id, sizeof s.id)) fail();
    std::vector<wchar_t> path(32768);
    DWORD length = GetFinalPathNameByHandleW(file, path.data(), static_cast<DWORD>(path.size()), FILE_NAME_NORMALIZED);
    if (!length || length >= path.size()) fail();
    s.finalPath.assign(path.data(), length);
    BCRYPT_ALG_HANDLE algorithm{}; BCRYPT_HASH_HANDLE hash{};
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, MS_PRIMITIVE_PROVIDER, 0) < 0) fail();
    try {
        DWORD objectSize = 0, received = 0;
        if (BCryptGetProperty(algorithm, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&objectSize),
                sizeof objectSize, &received, 0) < 0 || received != sizeof objectSize || !objectSize || objectSize > 1024 * 1024) fail();
        std::vector<unsigned char> object(objectSize);
        if (BCryptCreateHash(algorithm, &hash, object.data(), objectSize, nullptr, 0, 0) < 0) fail();
        LARGE_INTEGER start{}, size{};
        if (!GetFileSizeEx(file, &size) || size.QuadPart <= 0 || size.QuadPart > 32 * 1024 * 1024 ||
            !SetFilePointerEx(file, start, nullptr, FILE_BEGIN)) fail();
        std::array<unsigned char, 65536> buffer{}; DWORD count = 0;
        do {
            if (!ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &count, nullptr) ||
                (count && BCryptHashData(hash, buffer.data(), count, 0) < 0)) fail();
        } while (count);
        if (BCryptFinishHash(hash, s.hash.data(), static_cast<ULONG>(s.hash.size()), 0) < 0) fail();
        BCryptDestroyHash(hash); hash = nullptr;
        BCryptCloseAlgorithmProvider(algorithm, 0); algorithm = nullptr;
    } catch (...) {
        if (hash) BCryptDestroyHash(hash);
        if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
        throw;
    }
    return s;
}

bool same(const Snapshot& a, const Snapshot& b) {
    return a.id.VolumeSerialNumber == b.id.VolumeSerialNumber &&
        memcmp(&a.id.FileId, &b.id.FileId, sizeof a.id.FileId) == 0 && a.hash == b.hash &&
        CompareStringOrdinal(a.finalPath.c_str(), -1, b.finalPath.c_str(), -1, TRUE) == CSTR_EQUAL;
}

std::wstring snapshotText(const Snapshot& s) {
    const wchar_t digits[] = L"0123456789abcdef";
    std::wstring text = L"FILE_VOLUME=" + std::to_wstring(s.id.VolumeSerialNumber) + L" FILE_ID=";
    auto add = [&](unsigned char byte) { text += digits[byte >> 4]; text += digits[byte & 15]; };
    for (auto value : s.id.FileId.Identifier) add(value);
    text += L" SHA256=";
    for (auto value : s.hash) add(value);
    return text;
}

void printSnapshot(const Snapshot& s) {
    std::wprintf(L"%ls\n", snapshotText(s).c_str());
}

// A separate guest process returns the measured identity and access results.
// Never synthesize the console attestation or accept an unbounded stream.
void requireGuestReceipt(const wchar_t* phase, const Snapshot& snapshot, HANDLE child) {
    const auto expected = std::wstring(phase) + L" " + snapshotText(snapshot) + L" HIGH_NW=2 DENIED=15\r\n";
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    const auto end = GetTickCount64() + 20000;
    size_t pos = 0;
    while (pos < expected.size()) {
        DWORD pending = 0, received = 0;
        if (GetTickCount64() >= end || WaitForSingleObject(child, 0) != WAIT_TIMEOUT ||
            !PeekNamedPipe(input, nullptr, 0, nullptr, &pending, nullptr)) fail();
        if (!pending) { Sleep(20); continue; }
        char ch{};
        if (!ReadFile(input, &ch, 1, &received, nullptr) || received != 1 ||
            static_cast<unsigned char>(ch) != expected[pos++]) fail();
    }
}

std::wstring markerPath(const std::wstring& stage) {
    const auto marker = stage + L"\\bootstrap-fixture-plugin-path.txt";
    for (unsigned attempt = 0; attempt < 200; ++attempt) {
        Handle file{CreateFileW(marker.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr)};
        if (file.value != INVALID_HANDLE_VALUE) {
            char bytes[1024]{}; DWORD size = 0;
            if (!ReadFile(file.value, bytes, sizeof bytes - 1, &size, nullptr)) fail();
            if (size) {
                int needed = MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, bytes, static_cast<int>(size), nullptr, 0);
                if (needed <= 0 || needed > 240) fail();
                std::wstring path(static_cast<size_t>(needed), L'\0');
                if (!MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, bytes, static_cast<int>(size), path.data(), needed)) fail();
                if (path.size() <= stage.size() + 1 || _wcsnicmp(path.c_str(), stage.c_str(), stage.size()) != 0 ||
                    path[stage.size()] != L'\\' || path.find_first_of(L"\r\n") != std::wstring::npos || path.find(L'\0') != std::wstring::npos) fail();
                return path + L"\\System.dll";
            }
        } else if (GetLastError() != ERROR_FILE_NOT_FOUND) fail();
        Sleep(100);
    }
    fail();
}

Snapshot observePath(const std::wstring& path) {
    for (unsigned attempt = 0; attempt < 100; ++attempt) {
        Handle file{CreateFileW(path.c_str(), GENERIC_READ | FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT, nullptr)};
        if (file.value != INVALID_HANDLE_VALUE) return observe(file.value);
        if (GetLastError() != ERROR_FILE_NOT_FOUND) fail();
        Sleep(100);
    }
    fail();
}

// A failed debugger detach must not leave the child suspended while this host
// waits. Continue its events until it exits naturally; never terminate it.
bool detachOrDrain(DWORD pid, HANDLE child) {
    if (DebugActiveProcessStop(pid)) return true;
    while (WaitForSingleObject(child, 0) != WAIT_OBJECT_0) {
        DEBUG_EVENT event{};
        if (!WaitForDebugEvent(&event, 1000)) continue;
        if (event.dwDebugEventCode == LOAD_DLL_DEBUG_EVENT && event.u.LoadDll.hFile)
            CloseHandle(event.u.LoadDll.hFile);
        if (event.dwDebugEventCode == CREATE_PROCESS_DEBUG_EVENT && event.u.CreateProcessInfo.hFile)
            CloseHandle(event.u.CreateProcessInfo.hFile);
        DWORD result = event.dwDebugEventCode == EXCEPTION_DEBUG_EVENT &&
            event.u.Exception.ExceptionRecord.ExceptionCode != EXCEPTION_BREAKPOINT ? DBG_EXCEPTION_NOT_HANDLED : DBG_CONTINUE;
        ContinueDebugEvent(event.dwProcessId, event.dwThreadId, result);
    }
    return false;
}

void requireManualReceipt() {
    std::wprintf(L"Run the medium observer now; after its PASS, enter PRELOAD-VERIFIED within 60 seconds.\n");
    std::fflush(stdout);
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode = 0;
    if (!input || input == INVALID_HANDLE_VALUE || !GetConsoleMode(input, &mode)) fail();
    std::wstring answer;
    const auto deadline = GetTickCount64() + 60000;
    bool submitted = false;
    while (!submitted) {
        const auto now = GetTickCount64();
        if (now >= deadline) break;
        DWORD left = static_cast<DWORD>(deadline - now);
        if (WaitForSingleObject(input, left) != WAIT_OBJECT_0) break;
        INPUT_RECORD event{}; DWORD read = 0;
        if (!ReadConsoleInputW(input, &event, 1, &read) || read != 1) fail();
        if (event.EventType != KEY_EVENT || !event.Event.KeyEvent.bKeyDown) continue;
        wchar_t ch = event.Event.KeyEvent.uChar.UnicodeChar;
        if (ch == L'\r' || ch == L'\n') submitted = true;
        else if (ch == L'\b' && !answer.empty()) answer.pop_back();
        else if (ch >= L' ' && answer.size() < 63) answer.push_back(ch);
    }
    if (!submitted) fail();
    if (answer != L"PRELOAD-VERIFIED") fail();
}

void releaseChild(const std::wstring& stage) {
    const auto release = stage + L"\\bootstrap-fixture-release.txt";
    Handle file{CreateFileW(release.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr)};
    if (file.value == INVALID_HANDLE_VALUE) fail();
    static constexpr char receipt[] = "medium-observer-confirmed\n";
    DWORD written = 0;
    if (!WriteFile(file.value, receipt, sizeof receipt - 1, &written, nullptr) || written != sizeof receipt - 1) fail();
}
}

int wmain(int argc, wchar_t** argv) {
    const bool guest = argc == 2 && wcscmp(argv[1], L"--sandbox-observation") == 0;
    if (argc != 1 && !guest) return 2;
    if (guest) {
        wchar_t name[128]{};
        DWORD count = static_cast<DWORD>(std::size(name));
        if (!GetUserNameW(name, &count) || _wcsicmp(name, L"WDAGUtilityAccount") ||
            GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE) return 2;
    }
    HANDLE child = nullptr;
    DWORD pid = 0;
    bool attached = false, completed = false, matched = false, controlled = true;
    try {
        if (!SetDllDirectoryW(L"") || !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) fail();
        auto image = GetModuleHandleW(nullptr);
        VerifyEmbeddedIdentity(image, PegasusBootstrapIdentity::IdentityLength, PegasusBootstrapIdentity::IdentitySha256);
        ProtectedStage stage;
        Handle fixture{MaterializePinnedResource(image, 101, stage, PegasusBootstrapIdentity::ManagedLength, PegasusBootstrapIdentity::ManagedSha256)};
        Handle inert{MaterializePinnedResource(image, 102, stage, PegasusBootstrapIdentity::InnerLength, PegasusBootstrapIdentity::InnerSha256)};
        child = LaunchManagedVerifier(stage, {});
        stage.preserveForChild();
        pid = GetProcessId(child);
        try {
            if (!pid) fail();
            auto path = markerPath(stage.path());
            auto before = observePath(path); // share-all handle is closed before automatic extraction
            std::wprintf(L"PRELOAD_PATH=%ls\n", path.c_str()); printSnapshot(before); std::fflush(stdout);
            if (!DebugActiveProcess(pid)) fail();
            attached = true;
            // This API requires an active debugging connection. If it fails,
            // the surrounding catch detaches or continues events until the
            // child exits before this debugger process is allowed to finish.
            if (!DebugSetProcessKillOnExit(FALSE)) fail();
            if (guest) requireGuestReceipt(L"BEFORE", before, child);
            else requireManualReceipt();
            releaseChild(stage.path());
            for (unsigned attempt = 0; attempt < 900 && !matched; ++attempt) {
                DEBUG_EVENT event{};
                if (!WaitForDebugEvent(&event, 100)) {
                    if (GetLastError() != ERROR_SEM_TIMEOUT) fail();
                    continue;
                }
                DWORD continuation = DBG_CONTINUE;
                try {
                    if (event.dwDebugEventCode == LOAD_DLL_DEBUG_EVENT && event.u.LoadDll.hFile) {
                        Handle file{event.u.LoadDll.hFile};
                        std::vector<wchar_t> loadedPath(32768);
                        DWORD length = GetFinalPathNameByHandleW(file.value, loadedPath.data(), static_cast<DWORD>(loadedPath.size()), FILE_NAME_NORMALIZED);
                        if (length && length < loadedPath.size() &&
                            CompareStringOrdinal(loadedPath.data(), -1, before.finalPath.c_str(), -1, TRUE) == CSTR_EQUAL) {
                            auto loaded = observe(file.value);
                            if (!same(before, loaded)) fail();
                            printSnapshot(loaded);
                            matched = true;
                        }
                    } else if (event.dwDebugEventCode == CREATE_PROCESS_DEBUG_EVENT && event.u.CreateProcessInfo.hFile) {
                        CloseHandle(event.u.CreateProcessInfo.hFile);
                    } else if (event.dwDebugEventCode == EXCEPTION_DEBUG_EVENT &&
                        event.u.Exception.ExceptionRecord.ExceptionCode != EXCEPTION_BREAKPOINT) {
                        continuation = DBG_EXCEPTION_NOT_HANDLED;
                    } else if (event.dwDebugEventCode == EXIT_PROCESS_DEBUG_EVENT) {
                        fail();
                    }
                } catch (...) {
                    ContinueDebugEvent(event.dwProcessId, event.dwThreadId, continuation);
                    throw;
                }
                if (!ContinueDebugEvent(event.dwProcessId, event.dwThreadId, continuation)) { controlled = false; fail(); }
            }
            if (!matched) fail();
            if (!detachOrDrain(pid, child)) { controlled = false; fail(); }
            attached = false;
            std::wprintf(L"LOADED_MATCH=1\n"); std::fflush(stdout);
            if (guest) requireGuestReceipt(L"AFTER", before, child);
        } catch (...) {
            controlled = false;
            if (attached) { detachOrDrain(pid, child); attached = false; }
        }
        // No termination or replay on an observation failure.
        while (WaitForSingleObject(child, INFINITE) != WAIT_OBJECT_0) Sleep(1000);
        DWORD exitCode = 8;
        completed = GetExitCodeProcess(child, &exitCode) && exitCode == 0;
        CloseHandle(child); child = nullptr;
        fixture.close();
        inert.close();
        stage.childCompletedSuccessfully();
        bool cleaned = stage.cleanup();
        std::wprintf(L"CHILD_EXIT_OK=%d CLEANUP_OK=%d\n", completed ? 1 : 0, cleaned ? 1 : 0);
        return matched && controlled && completed && cleaned ? 0 : 1;
    } catch (...) {
        if (attached && child) detachOrDrain(pid, child);
        if (child) { while (WaitForSingleObject(child, INFINITE) != WAIT_OBJECT_0) Sleep(1000); CloseHandle(child); }
        return 1;
    }
}
