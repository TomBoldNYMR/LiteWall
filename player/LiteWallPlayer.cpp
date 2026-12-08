// LiteWallPlayer - the C++ video player for LiteWall.
//
// LiteWall (the tray app) starts this program when "Use the new C++ video player" is switched on. It reads the
// same settings files, puts the video behind the desktop icons on every screen, and decodes each video once for
// all the screens showing it. Two decoders take turns so the loop has no stutter.
//
// Messages from LiteWall go to a hidden window of class "LiteWallPlayerControl":
//   WM_APP+1  re-read the settings and rebuild         WM_APP+2  wParam 1 = paused by the user, 0 = playing
//   WM_APP+3  close
// Exit codes: 0 normal, 2 the desktop couldn't be found, 3 the video kept failing, 4 another copy is running.
//
// Plain Win32, Direct3D 11 and Media Foundation; no other libraries. Builds with Visual C++ and MinGW.

#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3d9.h>
#include <dxgi.h>
#include <mfapi.h>
#include <mfobjects.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <propvarutil.h>
#include <mferror.h>
#include <dwmapi.h>
#include <wtsapi32.h>
#include <psapi.h>
#include <bcrypt.h>
#include <shlobj.h>
#include <shellapi.h>
#include <mmsystem.h>
#include <atomic>
#include <condition_variable>
#include <functional>
#include <cmath>
#include <cstdio>
#include <cwchar>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <tuple>
#include <vector>

#ifdef GetCurrentTime
#undef GetCurrentTime   // an old Windows macro that would clash with IEngine::GetCurrentTime
#endif

using std::wstring;

// ============================================================================================ small helpers
static const wchar_t* kVersion = L"1.1";

static wstring AppDataDir()
{
    wchar_t* p = nullptr;
    wstring r;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_RoamingAppData, 0, nullptr, &p))) r = p;
    CoTaskMemFree(p);
    return r + L"\\LiteWall";
}

static wstring LocalAppDataDir()
{
    wchar_t* p = nullptr;
    wstring r;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &p))) r = p;
    CoTaskMemFree(p);
    return r + L"\\LiteWall";
}

static std::string ToUtf8(const wstring& w)
{
    if (w.empty()) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

static wstring FromUtf8(const std::string& s)
{
    if (s.empty()) return wstring();
    int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), (int)s.size(), nullptr, 0);
    wstring w(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), (int)s.size(), &w[0], n);
    return w;
}

static wstring Lower(const wstring& s)
{
    if (s.empty()) return s;
    wstring r(s);
    LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, s.c_str(), (int)s.size(), &r[0], (int)r.size(), nullptr, nullptr, 0);
    return r;
}

static wstring Trim(const wstring& s)
{
    size_t a = s.find_first_not_of(L" \t\r\n\xFEFF");
    if (a == wstring::npos) return wstring();
    size_t b = s.find_last_not_of(L" \t\r\n");
    return s.substr(a, b - a + 1);
}

static bool FileExists(const wstring& p)
{
    DWORD a = GetFileAttributesW(p.c_str());
    return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY);
}

static std::vector<wstring> ReadLines(const wstring& path)
{
    std::vector<wstring> lines;
    HANDLE f = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return lines;
    LARGE_INTEGER size;
    GetFileSizeEx(f, &size);
    std::string data((size_t)size.QuadPart, '\0');
    DWORD got = 0;
    if (size.QuadPart > 0) ReadFile(f, &data[0], (DWORD)size.QuadPart, &got, nullptr);
    CloseHandle(f);
    data.resize(got);
    if (data.size() >= 3 && (unsigned char)data[0] == 0xEF && (unsigned char)data[1] == 0xBB && (unsigned char)data[2] == 0xBF) data.erase(0, 3);
    wstring all = FromUtf8(data);
    size_t start = 0;
    while (start <= all.size())
    {
        size_t nl = all.find(L'\n', start);
        wstring line = all.substr(start, nl == wstring::npos ? wstring::npos : nl - start);
        if (!line.empty() && line.back() == L'\r') line.pop_back();
        lines.push_back(line);
        if (nl == wstring::npos) break;
        start = nl + 1;
    }
    return lines;
}

// ---------------------------------------------------------------------------------------- log (shared with LiteWall)
static std::mutex g_logLock;

static void Log(const wstring& msg)
{
    std::lock_guard<std::mutex> lock(g_logLock);
    wstring dir = AppDataDir();
    CreateDirectoryW(dir.c_str(), nullptr);
    SYSTEMTIME t;
    GetLocalTime(&t);
    wchar_t stamp[64];
    swprintf(stamp, 64, L"%04d-%02d-%02dT%02d:%02d:%02d  [player] ", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
    std::string line = ToUtf8(stamp + msg + L"\r\n");
    // LiteWall may be writing at the same moment: try a few times.
    for (int i = 0; i < 20; i++)
    {
        HANDLE f = CreateFileW((dir + L"\\litewall.log").c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
        if (f != INVALID_HANDLE_VALUE)
        {
            DWORD w;
            WriteFile(f, line.data(), (DWORD)line.size(), &w, nullptr);
            CloseHandle(f);
            return;
        }
        Sleep(15);
    }
}

// True when an environment variable is set to "1" (tests and diagnostics only).
static bool EnvIs1(const wchar_t* name)
{
    wchar_t v[8] = {};
    return GetEnvironmentVariableW(name, v, 8) == 1 && v[0] == L'1';
}

static wstring Hex(HRESULT hr)
{
    wchar_t b[16];
    swprintf(b, 16, L"0x%08X", (unsigned)hr);
    return b;
}

static wstring FileName(const wstring& p)
{
    size_t s = p.find_last_of(L"\\/");
    return s == wstring::npos ? p : p.substr(s + 1);
}

struct Failure
{
    wstring what;
    HRESULT hr;
};

static void Check(HRESULT hr, const wchar_t* what)
{
    if (FAILED(hr)) throw Failure{ what, hr };
}

template <class T> static void SafeRelease(T*& p)
{
    if (p) { p->Release(); p = nullptr; }
}

// ============================================================================================ settings
struct VideoOptions
{
    wstring scale = L"fill", anchor = L"center";
    bool mute = true;
    int volume = 40;
    double rate = 1;
    wstring file;   // what to open: the video or its optimised copy
    bool spareOnDemand = false;   // load the second decoder only near the restart (less memory)
};

struct PerVideo
{
    wstring scale, anchor = L"center";
    double speed = 1;
    int sound = -1;   // -1 = default, 0 off, 1 on
    int volume = 40;
    int optimise = -1;
};

struct Settings
{
    std::map<wstring, wstring> video;   // monitor device (lower case) or "*" -> path or "off"
    wstring scale = L"fill";
    bool sound = false;
    int volume = 40;
    bool pauseFullscreen = true, pauseMaximized = false, pauseBattery = true;
    wstring desktopMode = L"auto";
    bool modernLayered = false;
    bool spareOnDemand = false;
    std::map<wstring, PerVideo> perVideo;   // key: lower-case path

    static Settings Load()
    {
        Settings s;
        wstring dir = AppDataDir();
        for (auto& raw : ReadLines(dir + L"\\settings.ini"))
        {
            wstring line = Trim(raw);
            if (line.empty() || line[0] == L'#' || line[0] == L';') continue;
            size_t eq = line.find(L'=');
            if (eq == wstring::npos || eq == 0) continue;
            wstring k = Trim(line.substr(0, eq)), v = Trim(line.substr(eq + 1)), kl = Lower(k);
            if (kl.compare(0, 6, L"video:") == 0) { s.video[Lower(k.substr(6))] = v; continue; }
            if (kl == L"scale") s.scale = Lower(v);
            else if (kl == L"sound") s.sound = v == L"1";
            else if (kl == L"volume") s.volume = _wtoi(v.c_str());
            else if (kl == L"pausefullscreen") s.pauseFullscreen = v == L"1";
            else if (kl == L"pausemaximized") s.pauseMaximized = v == L"1";
            else if (kl == L"pausebattery") s.pauseBattery = v == L"1";
            else if (kl == L"desktopmode") s.desktopMode = Lower(v);
            else if (kl == L"modernlayered") s.modernLayered = v == L"1";
            else if (kl == L"spareondemand") s.spareOnDemand = v == L"1";
        }
        for (auto& line : ReadLines(dir + L"\\videos.tsv"))
        {
            std::vector<wstring> f;
            size_t a = 0;
            while (true)
            {
                size_t t = line.find(L'\t', a);
                f.push_back(line.substr(a, t == wstring::npos ? wstring::npos : t - a));
                if (t == wstring::npos) break;
                a = t + 1;
            }
            if (f.size() < 7 || f[0].empty()) continue;
            PerVideo p;
            p.scale = f[2];
            if (!f[3].empty()) p.anchor = f[3];
            double sp = wcstod(f[4].c_str(), nullptr);   // written with a dot, as in "1.25"
            if (sp > 0) p.speed = std::max(0.25, std::min(2.0, sp));
            p.sound = f[5] == L"1" ? 1 : f[5] == L"0" ? 0 : -1;
            p.volume = std::max(0, std::min(100, _wtoi(f[6].c_str())));
            if (f.size() >= 8) p.optimise = f[7] == L"1" ? 1 : f[7] == L"0" ? 0 : -1;
            s.perVideo[Lower(f[0])] = p;
        }
        return s;
    }

    wstring VideoFor(const wstring& device) const
    {
        auto it = video.find(Lower(device));
        if (it == video.end()) it = video.find(L"*");
        if (it == video.end() || it->second == L"off") return wstring();
        return it->second;
    }

    VideoOptions OptionsFor(const wstring& path) const;
};

// The optimised copy LiteWall made of a video, if any (same naming as LiteWall: part of a SHA-1 of path, size and date).
static wstring OptimisedCopy(const wstring& video)
{
    WIN32_FILE_ATTRIBUTE_DATA fa;
    if (!GetFileAttributesExW(video.c_str(), GetFileExInfoStandard, &fa)) return wstring();
    unsigned long long size = ((unsigned long long)fa.nFileSizeHigh << 32) | fa.nFileSizeLow;
    unsigned long long ft = ((unsigned long long)fa.ftLastWriteTime.dwHighDateTime << 32) | fa.ftLastWriteTime.dwLowDateTime;
    unsigned long long ticks = ft + 504911232000000000ULL;   // .NET ticks (since year 1)
    wchar_t num[64];
    swprintf(num, 64, L"|%llu|%llu", size, ticks);
    std::string key = ToUtf8(Lower(video) + num);

    BCRYPT_ALG_HANDLE alg = nullptr;
    unsigned char hash[20] = {};
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA1_ALGORITHM, nullptr, 0) != 0) return wstring();
    BCryptHash(alg, nullptr, 0, (PUCHAR)key.data(), (ULONG)key.size(), hash, 20);
    BCryptCloseAlgorithmProvider(alg, 0);
    wchar_t hex[41];
    for (int i = 0; i < 8; i++) swprintf(hex + i * 2, 3, L"%02X", hash[i]);
    wstring p = LocalAppDataDir() + L"\\optimised\\" + wstring(hex, 16) + L".mp4";
    return FileExists(p) ? p : wstring();
}

VideoOptions Settings::OptionsFor(const wstring& path) const
{
    PerVideo v;
    auto it = perVideo.find(Lower(path));
    if (it != perVideo.end()) v = it->second;
    VideoOptions o;
    bool snd = v.sound == -1 ? sound : v.sound == 1;
    o.scale = !v.scale.empty() ? v.scale : scale;
    o.anchor = v.anchor.empty() ? L"center" : v.anchor;
    o.mute = !snd;
    o.volume = v.sound == 1 ? v.volume : volume;
    o.rate = v.speed;
    o.file = path;
    o.spareOnDemand = spareOnDemand;
    if (v.optimise == 1)
    {
        wstring c = OptimisedCopy(path);
        if (!c.empty()) o.file = c;
    }
    return o;
}

// ============================================================================================ Media Engine declarations
// Declared here (not taken from a Windows SDK header) so the program builds the same way everywhere.
MIDL_INTERFACE("fee7c112-e776-42b5-9bbf-0048524e2bd5")
IEngineNotify : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE EventNotify(DWORD event, DWORD_PTR param1, DWORD param2) = 0;
};

struct NRect { float left, top, right, bottom; };
struct ARGB { BYTE b, g, r, a; };

MIDL_INTERFACE("98a1b0bb-03eb-4935-ae7c-93c1fa0e1c93")
IEngine : public IUnknown
{
    virtual void STDMETHODCALLTYPE GetError_() = 0;
    virtual void STDMETHODCALLTYPE SetErrorCode_() = 0;
    virtual void STDMETHODCALLTYPE SetSourceElements_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetSource(BSTR url) = 0;
    virtual void STDMETHODCALLTYPE GetCurrentSource_() = 0;
    virtual void STDMETHODCALLTYPE GetNetworkState_() = 0;
    virtual void STDMETHODCALLTYPE GetPreload_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetPreload(int preload) = 0;
    virtual void STDMETHODCALLTYPE GetBuffered_() = 0;
    virtual void STDMETHODCALLTYPE Load_() = 0;
    virtual void STDMETHODCALLTYPE CanPlayType_() = 0;
    virtual void STDMETHODCALLTYPE GetReadyState_() = 0;
    virtual void STDMETHODCALLTYPE IsSeeking_() = 0;
    virtual double STDMETHODCALLTYPE GetCurrentTime() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetCurrentTime(double t) = 0;
    virtual void STDMETHODCALLTYPE GetStartTime_() = 0;
    virtual double STDMETHODCALLTYPE GetDuration() = 0;
    virtual void STDMETHODCALLTYPE IsPaused_() = 0;
    virtual void STDMETHODCALLTYPE GetDefaultPlaybackRate_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetDefaultPlaybackRate(double r) = 0;
    virtual void STDMETHODCALLTYPE GetPlaybackRate_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetPlaybackRate(double r) = 0;
    virtual void STDMETHODCALLTYPE GetPlayed_() = 0;
    virtual void STDMETHODCALLTYPE GetSeekable_() = 0;
    virtual BOOL STDMETHODCALLTYPE IsEnded() = 0;
    virtual void STDMETHODCALLTYPE GetAutoPlay_() = 0;
    virtual void STDMETHODCALLTYPE SetAutoPlay_() = 0;
    virtual void STDMETHODCALLTYPE GetLoop_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetLoop(BOOL loop) = 0;
    virtual HRESULT STDMETHODCALLTYPE Play() = 0;
    virtual HRESULT STDMETHODCALLTYPE Pause() = 0;
    virtual void STDMETHODCALLTYPE GetMuted_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetMuted(BOOL muted) = 0;
    virtual void STDMETHODCALLTYPE GetVolume_() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetVolume(double v) = 0;
    virtual void STDMETHODCALLTYPE HasVideo_() = 0;
    virtual void STDMETHODCALLTYPE HasAudio_() = 0;
    virtual HRESULT STDMETHODCALLTYPE GetNativeVideoSize(DWORD* cx, DWORD* cy) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetVideoAspectRatio(DWORD* cx, DWORD* cy) = 0;
    virtual HRESULT STDMETHODCALLTYPE Shutdown() = 0;
    virtual HRESULT STDMETHODCALLTYPE TransferVideoFrame(IUnknown* dst, const NRect* src, const RECT* dstRect, const ARGB* border) = 0;
    virtual HRESULT STDMETHODCALLTYPE OnVideoStreamTick(LONGLONG* pts) = 0;
};

MIDL_INTERFACE("4D645ACE-26AA-4688-9BE1-DF3516990B93")
IEngineFactory : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE CreateInstance(DWORD flags, IMFAttributes* attrs, IEngine** engine) = 0;
};

MIDL_INTERFACE("eb533d5d-2db6-40f8-97a9-494692014f07")
IDeviceManager : public IUnknown
{
    virtual void STDMETHODCALLTYPE CloseDeviceHandle_() = 0;
    virtual void STDMETHODCALLTYPE GetVideoService_() = 0;
    virtual void STDMETHODCALLTYPE LockDevice_() = 0;
    virtual void STDMETHODCALLTYPE OpenDeviceHandle_() = 0;
    virtual HRESULT STDMETHODCALLTYPE ResetDevice(IUnknown* device, UINT token) = 0;
};

MIDL_INTERFACE("9B7E4E00-342C-4106-A19F-4F2704F689F0")
IMultithread_ : public IUnknown
{
    virtual void STDMETHODCALLTYPE Enter() = 0;
    virtual void STDMETHODCALLTYPE Leave() = 0;
    virtual BOOL STDMETHODCALLTYPE SetMultithreadProtected(BOOL on) = 0;
    virtual BOOL STDMETHODCALLTYPE GetMultithreadProtected() = 0;
};

static const GUID kClsidEngineFactory = { 0xB44392DA, 0x499B, 0x446b, { 0xA4, 0xCB, 0x00, 0x5F, 0xEA, 0xD0, 0xE6, 0xD5 } };
static const GUID kIidEngineFactory = { 0x4D645ACE, 0x26AA, 0x4688, { 0x9B, 0xE1, 0xDF, 0x35, 0x16, 0x99, 0x0B, 0x93 } };
static const GUID kIidEngineNotify = { 0xfee7c112, 0xe776, 0x42b5, { 0x9b, 0xbf, 0x00, 0x48, 0x52, 0x4e, 0x2b, 0xd5 } };
static const GUID kAttrCallback = { 0xc60381b8, 0x83a4, 0x41f8, { 0xa3, 0xd0, 0xde, 0x05, 0x07, 0x68, 0x49, 0xa9 } };
static const GUID kAttrDxgiManager = { 0x065702da, 0x1094, 0x486d, { 0x86, 0x17, 0xee, 0x7c, 0xc4, 0xee, 0x46, 0x48 } };
static const GUID kAttrOutputFormat = { 0x5066893c, 0x8cf9, 0x42bc, { 0x8b, 0x8a, 0x47, 0x22, 0x12, 0xe5, 0x27, 0x26 } };
static const GUID kIidMultithread = { 0x9B7E4E00, 0x342C, 0x4106, { 0xA1, 0x9F, 0x4F, 0x27, 0x04, 0xF6, 0x89, 0xF0 } };

typedef HRESULT(WINAPI* CreateDeviceManagerFn)(UINT* token, IDeviceManager** manager);

class EngineNotify final : public IEngineNotify
{
    std::atomic<long> refs{ 1 };
    std::function<void(DWORD, DWORD_PTR, DWORD)> handler;
public:
    explicit EngineNotify(std::function<void(DWORD, DWORD_PTR, DWORD)> h) : handler(std::move(h)) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** out) override
    {
        if (riid == IID_IUnknown || riid == kIidEngineNotify) { *out = static_cast<IEngineNotify*>(this); AddRef(); return S_OK; }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { long r = --refs; if (r == 0) delete this; return r; }
    HRESULT STDMETHODCALLTYPE EventNotify(DWORD ev, DWORD_PTR p1, DWORD p2) override
    {
        try { if (handler) handler(ev, p1, p2); } catch (...) {}
        return S_OK;
    }
    void Detach() { handler = nullptr; }
};

// How a frame gets from the graphics card into a screen's window.
//   Dxgi: a DXGI swap chain (newest, but layered windows don't update from it)
//   Gdi:  copied in with GDI (works with layered windows on most PCs)
//   D3d9: a Direct3D 9 swap chain, the way Windows' own video renderer (EVR) draws
enum class Output { Auto, Dxgi, Gdi, D3d9 };

static Output ParseOutput(const wstring& v)
{
    wstring l = Lower(v);
    return l == L"dxgi" ? Output::Dxgi : l == L"gdi" ? Output::Gdi : l == L"d3d9" ? Output::D3d9 : Output::Auto;
}

static const wchar_t* OutputName(Output o)
{
    return o == Output::Dxgi ? L"dxgi" : o == Output::Gdi ? L"gdi" : o == Output::D3d9 ? L"d3d9" : L"auto";
}

// The player's own settings (player.ini): what the output test found works on this PC.
struct PlayerPrefs
{
    Output output = Output::Auto;
    int layered = -1;   // -1 = use LiteWall's ModernLayered setting

    static wstring Path() { return AppDataDir() + L"\\player.ini"; }

    static PlayerPrefs Load()
    {
        PlayerPrefs p;
        for (auto& raw : ReadLines(Path()))
        {
            wstring line = Trim(raw);
            size_t eq = line.find(L'=');
            if (eq == wstring::npos) continue;
            wstring k = Lower(Trim(line.substr(0, eq))), v = Trim(line.substr(eq + 1));
            if (k == L"output") p.output = ParseOutput(v);
            else if (k == L"layered") p.layered = v == L"1" ? 1 : v == L"0" ? 0 : -1;
        }
        return p;
    }

    void Save() const
    {
        std::string text = ToUtf8(wstring(L"# Written by the LiteWall player's output test.\r\n# Output: auto | dxgi | gdi | d3d9    Layered: 1 | 0 | (empty = LiteWall's setting)\r\nOutput=")
            + OutputName(output) + L"\r\nLayered=" + (layered == 1 ? L"1" : layered == 0 ? L"0" : L"") + L"\r\n");
        HANDLE f = CreateFileW(Path().c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
        if (f != INVALID_HANDLE_VALUE) { DWORD w; WriteFile(f, text.data(), (DWORD)text.size(), &w, nullptr); CloseHandle(f); }
    }
};

// ============================================================================================ one decoder for several screens
//
// The Media Engine decodes straight into graphics-card memory. A render thread copies each new frame into every
// screen's window: through a DXGI swap chain for plain windows, and with GDI for "layered" windows (the 24H2
// desktop needs those, and they only update through GDI). Screens of the same size share one scaled picture.
class SharedVideo
{
public:
    struct Target
    {
        void* owner = nullptr;
        HWND hwnd = nullptr;
        int w = 0, h = 0;
        Output mode = Output::Dxgi;
        bool gdi = false;                 // the picture lives in a texture of its own (GDI and Direct3D 9)
        IDXGISwapChain* swap = nullptr;
        ID3D11Texture2D* tex = nullptr;   // swap chain buffer (DXGI) or shared picture (GDI, Direct3D 9)
        IDXGISurface1* surface = nullptr;
        IDirect3DSwapChain9* swap9 = nullptr;
        IDirect3DTexture9* tex9 = nullptr;
        ID3D11RenderTargetView* rtv = nullptr;
        int texW = 0, texH = 0;
        std::atomic<bool> paused{ false };
        std::atomic<bool> drawn{ false };
    };

    std::atomic<bool> faulted{ false };
    std::atomic<int> frames{ 0 }, seamless{ 0 }, stalls{ 0 }, longestGap{ 0 }, loops{ 0 };
    ULONGLONG beganAt = 0;
    bool Playing() { return !enginePaused; }

    SharedVideo(const wstring& file, const VideoOptions& o) : url(file), scale(o.scale), anchor(o.anchor)
    {
        mute = o.mute;
        onDemand = o.spareOnDemand || EnvIs1(L"LITEWALL_ONDEMAND");
        volume = std::max(0, std::min(100, o.volume)) / 100.0;
        rate = o.rate > 0 ? o.rate : 1;
        try
        {
            Check(MFStartup(MF_VERSION, MFSTARTUP_FULL), L"MFStartup");
            mfStarted = true;
            CreateDevice();
            auto create = (CreateDeviceManagerFn)GetProcAddress(GetModuleHandleW(L"mfplat.dll"), "MFCreateDXGIDeviceManager");
            if (!create) throw Failure{ L"MFCreateDXGIDeviceManager", E_NOTIMPL };
            UINT token = 0;
            Check(create(&token, &manager), L"MFCreateDXGIDeviceManager");
            Check(manager->ResetDevice(device, token), L"ResetDevice");

            notify[0] = new EngineNotify([this](DWORD e, DWORD_PTR a, DWORD b) { OnEvent(0, e, a, b); });
            notify[1] = new EngineNotify([this](DWORD e, DWORD_PTR a, DWORD b) { OnEvent(1, e, a, b); });
            engines[0] = MakeEngine(notify[0]);
            try { if (!noSpare && !onDemand) engines[1] = MakeEngine(notify[1]); }
            catch (const Failure& f) { Log(L"Seamless looping unavailable: " + f.what + L" " + Hex(f.hr)); }
            ownerOf[0] = engines[0];
            ownerOf[1] = engines[1];
            active = engines[0];
            spare = engines[1];
            // On demand, the playing decoder loops by itself too: if the spare isn't ready in time, the loop still happens.
            Setup(active, spare == nullptr || onDemand, mute);
            if (spare) Setup(spare, false, true);
        }
        catch (...)
        {
            Release();
            throw;
        }
    }

    ~SharedVideo() { Stop(); }

    int ScreenCount() { std::lock_guard<std::mutex> l(gate); return (int)targets.size(); }

    // One screen's window. Called on the UI thread before Begin.
    void AddTarget(void* owner, HWND hwnd, Output want = Output::Auto)
    {
        RECT rc;
        GetClientRect(hwnd, &rc);
        auto t = std::make_shared<Target>();
        t->owner = owner;
        t->hwnd = hwnd;
        t->w = std::max(1L, rc.right - rc.left);
        t->h = std::max(1L, rc.bottom - rc.top);
        // Layered windows only update through GDI; Stretch also goes through GDI (the Media Engine keeps the shape).
        bool layered = (GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & WS_EX_LAYERED) != 0;
        t->mode = want != Output::Auto ? want : layered ? Output::Gdi : Output::Dxgi;
        if (t->mode == Output::Dxgi && scale == L"stretch") t->mode = Output::Gdi;   // the Media Engine keeps the shape; GDI can stretch
        t->gdi = t->mode != Output::Dxgi;
        if (!t->gdi)
        {
            DXGI_SWAP_CHAIN_DESC d = {};
            d.BufferDesc.Width = t->w;
            d.BufferDesc.Height = t->h;
            d.BufferDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            d.SampleDesc.Count = 1;
            d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            d.BufferCount = 1;
            d.OutputWindow = hwnd;
            d.Windowed = TRUE;
            d.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;
            Check(factory->CreateSwapChain(device, &d, &t->swap), L"CreateSwapChain");
            factory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER);
            HRESULT hr = t->swap->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&t->tex);
            if (FAILED(hr)) { SafeRelease(t->swap); Check(hr, L"GetBuffer"); }
        }
        std::lock_guard<std::mutex> l(gate);
        targets.push_back(t);
    }

    void Begin()
    {
        if (started) return;
        started = true;
        WIN32_FILE_ATTRIBUTE_DATA fa;
        if (GetFileAttributesExW(url.c_str(), GetFileExInfoStandard, &fa)) fileBytes = ((long long)fa.nFileSizeHigh << 32) | fa.nFileSizeLow;
        openedAt = beganAt = GetTickCount64();
        BSTR b = SysAllocString(url.c_str());
        HRESULT hr = active->SetSource(b);
        if (SUCCEEDED(hr) && spare && FAILED(spare->SetSource(b))) { std::lock_guard<std::mutex> l(gate); DropSpare(L"it couldn't open the video"); }
        SysFreeString(b);
        Check(hr, L"SetSource");
        thread = std::thread([this] { Loop(); });
        ApplyPause();
    }

    void SetPaused(void* owner, bool p)
    {
        {
            std::lock_guard<std::mutex> l(gate);
            for (auto& t : targets) if (t->owner == owner) t->paused = p;
        }
        ApplyPause();
    }

    void SetPausedAll(bool p)
    {
        {
            std::lock_guard<std::mutex> l(gate);
            for (auto& t : targets) t->paused = p;
        }
        ApplyPause();
    }

    void Redraw(void* owner)
    {
        if (frames == 0) return;   // nothing to draw yet
        std::lock_guard<std::mutex> l(gate);
        for (auto& t : targets) if (t->owner == owner) t->drawn = false;
        redrawWanted = true;
    }

    void Stop()
    {
        {
            std::lock_guard<std::mutex> l(gate);
            stop = true;
        }
        if (thread.joinable())
        {
            wakeCv.notify_all();
            thread.join();
        }
        Release();
    }

    wstring Stats()
    {
        wchar_t b[200];
        swprintf(b, 200, L"%d frames, %d seamless loops, %d stalls (longest gap %d ms), drawing with ", frames.load(), seamless.load(), stalls.load(), longestGap.load());
        wstring r = b;
        std::lock_guard<std::mutex> l(gate);
        std::set<wstring> modes;
        for (auto& t : targets) modes.insert(OutputName(t->mode));
        for (auto& m : modes) r += m + L" ";
        return r;
    }

private:
    wstring url, scale, anchor;
    bool mute = true;
    double volume = 0.4, rate = 1;
    std::mutex gate;
    std::vector<std::shared_ptr<Target>> targets;
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    IDirect3D9Ex* d3d9 = nullptr;
    IDirect3DDevice9Ex* dev9 = nullptr;
    ID3D11Query* query = nullptr;   // waits for a frame to finish before Direct3D 9 reads it
    IDXGIFactory* factory = nullptr;
    IDeviceManager* manager = nullptr;
    EngineNotify* notify[2] = { nullptr, nullptr };
    IEngine* engines[2] = { nullptr, nullptr };
    IEngine* ownerOf[2] = { nullptr, nullptr };   // which engine each notify belongs to
    IEngine* active = nullptr;
    IEngine* spare = nullptr;
    bool mfStarted = false, started = false;
    std::atomic<bool> stop{ false }, enginePaused{ true }, handoff{ false };
    bool loggedLoop = false;
    bool onDemand = false, metaDone = false;
    std::atomic<bool> spareMaking{ false }, spareBroken{ false };
    std::thread maker, retirer;
    double handoffFrom = 0;
    std::atomic<bool> spareFailed{ false }, redrawWanted{ false };
    ULONGLONG handoffSince = 0, openedAt = 0;
    long long fileBytes = 0;
    std::atomic<int> videoW{ 0 }, videoH{ 0 }, aspX{ 0 }, aspY{ 0 };
    bool traceEvents = EnvIs1(L"LITEWALL_TRACE");
    bool keepAudio = EnvIs1(L"LITEWALL_KEEPAUDIO");   // tests only
    bool noSpare = EnvIs1(L"LITEWALL_NOSPARE");       // tests only
    std::thread thread;
    std::condition_variable_any wakeCv;

    void CreateDevice()
    {
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context);
        if (FAILED(hr)) hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context);
        if (FAILED(hr)) hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context);
        Check(hr, L"D3D11CreateDevice");
        IMultithread_* mt = nullptr;
        if (SUCCEEDED(device->QueryInterface(kIidMultithread, (void**)&mt))) { mt->SetMultithreadProtected(TRUE); mt->Release(); }
        IDXGIDevice* dxgi = nullptr;
        IDXGIAdapter* adapter = nullptr;
        Check(device->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgi), L"IDXGIDevice");
        hr = dxgi->GetAdapter(&adapter);
        dxgi->Release();
        Check(hr, L"GetAdapter");
        hr = adapter->GetParent(__uuidof(IDXGIFactory), (void**)&factory);
        adapter->Release();
        Check(hr, L"IDXGIFactory");
    }

    IEngine* MakeEngine(IEngineNotify* callback)
    {
        IMFAttributes* attrs = nullptr;
        Check(MFCreateAttributes(&attrs, 3), L"MFCreateAttributes");
        IEngineFactory* cf = nullptr;
        IEngine* e = nullptr;
        HRESULT hr = attrs->SetUnknown(kAttrCallback, callback);
        if (SUCCEEDED(hr)) hr = attrs->SetUnknown(kAttrDxgiManager, manager);
        if (SUCCEEDED(hr)) hr = attrs->SetUINT32(kAttrOutputFormat, DXGI_FORMAT_B8G8R8A8_UNORM);
        if (SUCCEEDED(hr)) hr = CoCreateInstance(kClsidEngineFactory, nullptr, CLSCTX_INPROC_SERVER, kIidEngineFactory, (void**)&cf);
        // With sound off, FORCEMUTE skips the audio pipeline entirely (no audio decoder or output device).
        DWORD flags = mute && !keepAudio ? 0x4 /* MF_MEDIA_ENGINE_FORCEMUTE */ : 0;
        if (SUCCEEDED(hr)) hr = cf->CreateInstance(flags, attrs, &e);
        SafeRelease(cf);
        attrs->Release();
        Check(hr, L"create Media Engine");
        return e;
    }

    void Setup(IEngine* e, bool loop, bool muted)
    {
        e->SetLoop(loop);
        e->SetPreload(4);   // automatic: get the first frame ready
        e->SetMuted(muted);
        e->SetVolume(volume);
        e->SetDefaultPlaybackRate(rate);
        e->SetPlaybackRate(rate);
    }

    void ApplyPause()
    {
        std::lock_guard<std::mutex> l(gate);
        if (stop || !active || !started) return;
        bool all = true;
        for (auto& t : targets) if (!t->paused) all = false;
        if (all && !enginePaused)
        {
            enginePaused = true;
            active->Pause();
            if (handoff) spare->Pause();
        }
        else if (!all && enginePaused)
        {
            enginePaused = false;
            active->Play();
            if (handoff) spare->Play();
            wakeCv.notify_all();
        }
    }

    // Called with `gate` held.
    void DropSpare(const wstring& why)
    {
        if (!spare) return;
        Log(L"Seamless looping turned off: " + why + L".");
        spareBroken = true;
        spare->Pause();
        handoff = false;
        spare = nullptr;   // released with the others at the end
        active->SetLoop(TRUE);
        if (active->IsEnded()) { active->SetCurrentTime(0); if (!enginePaused) active->Play(); }
    }

    void OnEvent(int which, DWORD ev, DWORD_PTR p1, DWORD p2)
    {
        if (stop) return;
        IEngine* e = ownerOf[which];
        if (traceEvents) Log(L"event " + std::to_wstring(ev) + L" from decoder " + std::to_wstring(which) + L" (" + std::to_wstring((long long)p1) + L", " + Hex((HRESULT)p2) + L")");
        if (ev == 10 && !metaDone)   // the video's details, once
        {
            metaDone = true;
            DWORD w = 0, h = 0, ax = 0, ay = 0;
            e->GetNativeVideoSize(&w, &h);
            if (SUCCEEDED(e->GetVideoAspectRatio(&ax, &ay)) && ax > 0 && ay > 0) { aspX = ax; aspY = ay; }
            videoW = w;
            videoH = h;
            openedAt = GetTickCount64();
            int n;
            { std::lock_guard<std::mutex> l(gate); n = (int)targets.size(); }
            wchar_t b[160];
            swprintf(b, 160, L" (%ux%u, %lld MB), decoded once for %d screen%s", w, h, fileBytes / 1048576, n, n == 1 ? L"" : L"s");
            Log(L"Video opened: " + FileName(url) + b);
        }
        else if (ev == 5 || ev == 1014)   // error / rendering error
        {
            if (e == spare && !handoff) { spareFailed = true; return; }   // only the waiting decoder: carry on without it
            if (!faulted.exchange(true)) Log(L"Video stopped: Media Engine error " + std::to_wstring((long long)p1) + L", " + Hex((HRESULT)p2));
        }
        else if (ev == 1012)
        {
            if (!faulted.exchange(true)) Log(L"Video stopped: the graphics device was lost.");
        }
    }

    // Source and destination rectangles. Returns true when there are black bars to paint.
    bool Rects(int w, int h, NRect& s, RECT& d, bool forGdiStretch)
    {
        s = { 0, 0, 1, 1 };
        d = { 0, 0, w, h };
        int vw = videoW, vh = videoH;
        if (vw <= 0 || vh <= 0 || forGdiStretch) return false;
        double vAR = aspX > 0 && aspY > 0 ? (double)aspX / aspY : (double)vw / vh;
        double sAR = (double)w / h;
        if (scale == L"fit")
        {
            if (vAR > sAR) { int hh = (int)std::lround(w / vAR); d.top = (h - hh) / 2; d.bottom = d.top + hh; }
            else if (vAR < sAR) { int ww = (int)std::lround(h * vAR); d.left = (w - ww) / 2; d.right = d.left + ww; }
            return d.top > 0 || d.left > 0;
        }
        if (vAR > sAR)
        {
            float f = (float)(sAR / vAR);
            s.left = anchor == L"left" ? 0 : anchor == L"right" ? 1 - f : (1 - f) / 2;
            s.right = s.left + f;
        }
        else if (vAR < sAR)
        {
            float f = (float)(vAR / sAR);
            s.top = anchor == L"top" ? 0 : anchor == L"bottom" ? 1 - f : (1 - f) / 2;
            s.bottom = s.top + f;
        }
        return false;
    }

    // The picture size for a GDI window: the window's size, or for Stretch the video's shape at the window's width.
    void GdiSize(const Target& t, int& w, int& h)
    {
        w = t.w; h = t.h;
        if (scale != L"stretch") return;
        int vw = videoW, vh = videoH;
        if (vw <= 0 || vh <= 0) return;
        double vAR = aspX > 0 && aspY > 0 ? (double)aspX / aspY : (double)vw / vh;
        h = std::max(1, (int)std::lround(w / vAR));
    }

    // The picture texture for a GDI or Direct3D 9 screen; screens of the same size and kind share one. Render thread.
    void EnsureTexture(Target& t, std::map<std::tuple<int, int, int>, Target*>& made)
    {
        int w, h;
        GdiSize(t, w, h);
        if (t.tex && t.texW == w && t.texH == h) return;
        SafeRelease(t.rtv); SafeRelease(t.surface); SafeRelease(t.tex); SafeRelease(t.tex9);
        auto key = std::make_tuple(w, h, (int)t.mode);
        auto it = made.find(key);
        if (it != made.end() && it->second->tex)
        {
            Target& twin = *it->second;
            t.tex = twin.tex; t.tex->AddRef();
            if (twin.surface) { t.surface = twin.surface; t.surface->AddRef(); }
            if (twin.tex9) { t.tex9 = twin.tex9; t.tex9->AddRef(); }
            t.texW = w; t.texH = h;
            return;
        }
        D3D11_TEXTURE2D_DESC d = {};
        d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1;
        d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        d.SampleDesc.Count = 1;
        d.Usage = D3D11_USAGE_DEFAULT;
        d.BindFlags = D3D11_BIND_RENDER_TARGET | (t.mode == Output::D3d9 ? D3D11_BIND_SHADER_RESOURCE : 0);
        d.MiscFlags = t.mode == Output::D3d9 ? D3D11_RESOURCE_MISC_SHARED : D3D11_RESOURCE_MISC_GDI_COMPATIBLE;
        Check(device->CreateTexture2D(&d, nullptr, &t.tex), L"CreateTexture2D");
        if (t.mode == Output::Gdi) Check(t.tex->QueryInterface(__uuidof(IDXGISurface1), (void**)&t.surface), L"IDXGISurface1");
        else
        {
            // Direct3D 9 opens the same texture through a shared handle.
            IDXGIResource* res = nullptr;
            HANDLE shared = nullptr;
            Check(t.tex->QueryInterface(__uuidof(IDXGIResource), (void**)&res), L"IDXGIResource");
            HRESULT hr = res->GetSharedHandle(&shared);
            res->Release();
            Check(hr, L"GetSharedHandle");
            EnsureD3d9(t);
            Check(dev9->CreateTexture(w, h, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &t.tex9, &shared), L"open shared texture in Direct3D 9");
        }
        t.texW = w; t.texH = h;
        made[key] = &t;
    }

    void EnsureD3d9(Target& t)
    {
        if (!d3d9) Check(Direct3DCreate9Ex(D3D_SDK_VERSION, &d3d9), L"Direct3DCreate9Ex");
        D3DPRESENT_PARAMETERS pp = {};
        pp.BackBufferWidth = t.w;
        pp.BackBufferHeight = t.h;
        pp.BackBufferFormat = D3DFMT_X8R8G8B8;
        pp.BackBufferCount = 1;
        pp.SwapEffect = D3DSWAPEFFECT_COPY;
        pp.hDeviceWindow = t.hwnd;
        pp.Windowed = TRUE;
        pp.PresentationInterval = D3DPRESENT_INTERVAL_IMMEDIATE;
        if (!dev9)
        {
            Check(d3d9->CreateDeviceEx(D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, t.hwnd,
                D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE, &pp, nullptr, &dev9), L"CreateDeviceEx");
            Check(dev9->GetSwapChain(0, &t.swap9), L"GetSwapChain");
            D3D11_QUERY_DESC qd = { D3D11_QUERY_EVENT, 0 };
            device->CreateQuery(&qd, &query);
        }
        else if (!t.swap9) Check(dev9->CreateAdditionalSwapChain(&pp, &t.swap9), L"CreateAdditionalSwapChain");
    }

    // Wait (briefly) until the graphics card has finished writing the frame, so Direct3D 9 doesn't read half of it.
    void FinishFrame()
    {
        if (!query) { context->Flush(); return; }
        context->End(query);
        context->Flush();
        for (int i = 0; i < 200 && context->GetData(query, nullptr, 0, 0) == S_FALSE; i++) Sleep(0);
    }

    HRESULT Present9(Target& t)
    {
        if (!t.swap9) EnsureD3d9(t);
        IDirect3DSurface9* src = nullptr;
        IDirect3DSurface9* back = nullptr;
        HRESULT hr = t.tex9->GetSurfaceLevel(0, &src);
        if (SUCCEEDED(hr)) hr = t.swap9->GetBackBuffer(0, D3DBACKBUFFER_TYPE_MONO, &back);
        if (SUCCEEDED(hr)) hr = dev9->StretchRect(src, nullptr, back, nullptr, D3DTEXF_LINEAR);
        SafeRelease(src);
        SafeRelease(back);
        if (SUCCEEDED(hr)) hr = t.swap9->Present(nullptr, nullptr, t.hwnd, nullptr, 0);
        return hr;
    }

    HRESULT Blit(Target& t)
    {
        HDC src = nullptr;
        HRESULT hr = t.surface->GetDC(FALSE, &src);
        if (FAILED(hr)) return hr;
        HDC dst = GetDC(t.hwnd);
        if (dst)
        {
            if (t.texW == t.w && t.texH == t.h) BitBlt(dst, 0, 0, t.w, t.h, src, 0, 0, SRCCOPY);
            else
            {
                SetStretchBltMode(dst, HALFTONE);
                SetBrushOrgEx(dst, 0, 0, nullptr);
                StretchBlt(dst, 0, 0, t.w, t.h, src, 0, 0, t.texW, t.texH, SRCCOPY);
            }
            ReleaseDC(t.hwnd, dst);
        }
        t.surface->ReleaseDC(nullptr);
        return S_OK;
    }

    void Clear(Target& t)
    {
        if (!t.rtv && FAILED(device->CreateRenderTargetView(t.tex, nullptr, &t.rtv))) return;
        const float black[4] = { 0, 0, 0, 1 };
        context->ClearRenderTargetView(t.rtv, black);
    }

    void MakeSpareSoon()
    {
        spareMaking = true;
        if (maker.joinable()) maker.join();
        maker = std::thread([this]
        {
            CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            int slot;
            { std::lock_guard<std::mutex> l(gate); slot = engines[0] == active ? 1 : 0; }
            IEngine* e = nullptr;
            try
            {
                e = MakeEngine(notify[slot]);
                ownerOf[slot] = e;
                Setup(e, false, true);
                BSTR b = SysAllocString(url.c_str());
                HRESULT hr = e->SetSource(b);
                SysFreeString(b);
                Check(hr, L"SetSource");
            }
            catch (const Failure& f)
            {
                Log(L"Couldn't load the second decoder (" + f.what + L" " + Hex(f.hr) + L"); the video will loop without it.");
                spareBroken = true;
                if (e) { e->Shutdown(); e->Release(); e = nullptr; }
            }
            {
                std::lock_guard<std::mutex> l(gate);
                if (e && !stop) { engines[slot] = e; spare = e; e = nullptr; }
            }
            if (e) { e->Shutdown(); e->Release(); }
            spareMaking = false;
            CoUninitialize();
        });
    }

    void Retire(IEngine* old)
    {
        if (retirer.joinable()) retirer.join();
        retirer = std::thread([old]
        {
            CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            old->Shutdown();
            old->Release();
            CoUninitialize();
        });
    }

    void LoggedLoop()
    {
        if (loggedLoop) return;
        loggedLoop = true;
        double secs = (GetTickCount64() - openedAt) / 1000.0;
        wchar_t b[160];
        if (secs > 1 && fileBytes > 0) swprintf(b, 160, L"Video reached its end after about %.0f s, about %.0f Mbit/s; looping%s", secs, fileBytes * 8 / secs / 1e6, spare || onDemand ? L" seamlessly." : L".");
        else swprintf(b, 160, L"Video reached its end after about %.0f s; looping%s", secs, spare || onDemand ? L" seamlessly." : L".");
        Log(b);
    }

    void Loop()
    {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        timeBeginPeriod(1);   // 1 ms sleeps while a video plays
        ULONGLONG lastFrameAt = 0;
        double lastTime = 0;
        const ARGB border = { 0, 0, 0, 255 };
        int transferFailures = 0;
        std::mutex waitLock;
        try
        {
            while (true)
            {
                {
                    std::lock_guard<std::mutex> l(gate);
                    if (stop) break;
                }
                if (faulted) break;
                if (enginePaused && !redrawWanted)
                {
                    std::unique_lock<std::mutex> w(waitLock);
                    wakeCv.wait_for(w, std::chrono::milliseconds(300));
                    continue;
                }
                loops++;
                LONGLONG pts = 0;
                if (spareFailed.exchange(false)) { std::lock_guard<std::mutex> l(gate); DropSpare(L"the second decoder reported an error"); }

                if (onDemand && !spare && !spareMaking && !spareBroken && !enginePaused)
                {
                    // Load the spare about 3 seconds before the restart, on a thread of its own so playback doesn't stutter.
                    double d = active->GetDuration(), now = active->GetCurrentTime();
                    if (d > 0.5 && std::isfinite(d) && d - now <= 3.0 * rate) MakeSpareSoon();
                }
                if (spare && !handoff && !enginePaused)
                {
                    // Start the spare about a frame before the end, so its first frame is ready in time.
                    double d = active->GetDuration(), now = active->GetCurrentTime();
                    if (d > 0.5 && std::isfinite(d) && now >= d - 0.03 * rate)
                    {
                        std::lock_guard<std::mutex> l(gate);
                        if (!stop && !enginePaused && spare) { spare->Play(); handoff = true; handoffSince = GetTickCount64(); handoffFrom = now; }
                    }
                }

                bool fresh;
                if (handoff && spare->OnVideoStreamTick(&pts) == S_OK)
                {
                    // The spare has its first frame: it takes over, and the old one rewinds out of sight.
                    std::lock_guard<std::mutex> l(gate);
                    IEngine* old = active;
                    active = spare; spare = old; handoff = false;
                    active->SetMuted(mute);
                    if (onDemand)
                    {
                        // Close the old decoder (on another thread: shutting down can take a moment) to free its memory.
                        active->SetLoop(TRUE);
                        spare = nullptr;
                        for (int i = 0; i < 2; i++) if (engines[i] == old) engines[i] = nullptr;
                        Retire(old);
                    }
                    else
                    {
                        spare->SetMuted(TRUE);
                        spare->Pause();
                        spare->SetCurrentTime(0);
                    }
                    seamless++;
                    LoggedLoop();
                    fresh = true;
                }
                else
                {
                    fresh = active->OnVideoStreamTick(&pts) == S_OK;
                    if (handoff && active->GetCurrentTime() + 0.5 < handoffFrom)
                    {
                        // The playing decoder looped by itself first: put the spare back at the start for next time.
                        std::lock_guard<std::mutex> l(gate);
                        spare->Pause();
                        spare->SetCurrentTime(0);
                        handoff = false;
                    }
                    else if (handoff && GetTickCount64() - handoffSince > 2000) { std::lock_guard<std::mutex> l(gate); DropSpare(L"the second decoder didn't start in time"); }
                }
                bool redraw = redrawWanted.exchange(false);
                if (!fresh && !redraw) { Sleep(1); continue; }

                std::vector<std::shared_ptr<Target>> list;
                { std::lock_guard<std::mutex> l(gate); list = targets; }
                std::map<std::tuple<int, int, int>, Target*> made;
                bool finished = false;
                std::set<ID3D11Texture2D*> done;
                for (auto& tp : list)
                {
                    Target& t = *tp;
                    if (t.paused && t.drawn && !redraw) continue;
                    if (t.gdi) EnsureTexture(t, made);
                    if (!done.count(t.tex))
                    {
                        NRect s; RECT d;
                        bool bars = Rects(t.gdi ? t.texW : t.w, t.gdi ? t.texH : t.h, s, d, t.gdi && scale == L"stretch");
                        if (bars) Clear(t);
                        HRESULT thr = active->TransferVideoFrame(t.tex, &s, &d, &border);
                        if (FAILED(thr))
                        {
                            // Can happen just before the first frame or while the decoders swap: only give up if it keeps happening.
                            if (++transferFailures >= 60 && !faulted.exchange(true)) Log(L"Video stopped: TransferVideoFrame " + Hex(thr));
                            break;
                        }
                        transferFailures = 0;
                        done.insert(t.tex);
                        finished = false;
                    }
                    if (t.mode == Output::D3d9)
                    {
                        if (!finished) { FinishFrame(); finished = true; }
                        HRESULT hr = Present9(t);
                        if (hr == D3DERR_DEVICELOST || hr == D3DERR_DEVICEHUNG || hr == D3DERR_DEVICEREMOVED) { if (!faulted.exchange(true)) Log(L"Video stopped: Direct3D 9 " + Hex(hr)); break; }
                    }
                    else if (t.gdi) Blit(t);
                    else
                    {
                        HRESULT hr = t.swap->Present(0, 0);
                        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) { if (!faulted.exchange(true)) Log(L"Video stopped: the graphics device was reset."); break; }
                    }
                    t.drawn = true;
                }
                if (fresh)
                {
                    frames++;
                    ULONGLONG nowT = GetTickCount64();
                    if (frames > 30)
                    {
                        int gap = (int)(nowT - lastFrameAt);
                        if (gap > longestGap) longestGap = gap;
                        if (gap > 150) stalls++;
                    }
                    lastFrameAt = nowT;
                    if (!spare)
                    {
                        double now = active->GetCurrentTime();
                        if (now + 0.5 < lastTime) LoggedLoop();
                        lastTime = now;
                    }
                }
                Sleep(1);
            }
        }
        catch (const Failure& f) { if (!faulted.exchange(true)) Log(L"Video stopped: " + f.what + L" " + Hex(f.hr)); }
        catch (...) { if (!faulted.exchange(true)) Log(L"Video stopped: unexpected error on the video thread."); }
        timeEndPeriod(1);
        CoUninitialize();
    }

    void Release()
    {
        if (maker.joinable()) maker.join();
        if (retirer.joinable()) retirer.join();
        for (int i = 0; i < 2; i++)
        {
            if (notify[i]) notify[i]->Detach();
            if (engines[i]) { engines[i]->Shutdown(); SafeRelease(engines[i]); }
        }
        active = spare = nullptr;
        for (auto& t : targets)
        {
            SafeRelease(t->rtv); SafeRelease(t->surface); SafeRelease(t->tex); SafeRelease(t->swap);
            SafeRelease(t->swap9); SafeRelease(t->tex9);
        }
        targets.clear();
        for (int i = 0; i < 2; i++) SafeRelease(notify[i]);
        SafeRelease(query);
        SafeRelease(dev9);
        SafeRelease(d3d9);
        SafeRelease(manager);
        SafeRelease(factory);
        SafeRelease(context);
        SafeRelease(device);
        if (mfStarted) { mfStarted = false; MFShutdown(); }
    }
};

// ============================================================================================ the desktop layer
struct DesktopInfo
{
    HWND parent = nullptr, defView = nullptr;
    bool modern = false;
};

static BOOL CALLBACK FindIconWorker(HWND h, LPARAM l)
{
    if (FindWindowExW(h, nullptr, L"SHELLDLL_DefView", nullptr))
        *(HWND*)l = FindWindowExW(nullptr, h, L"WorkerW", nullptr);
    return TRUE;
}

static bool FindDesktop(const wstring& mode, DesktopInfo& out)
{
    HWND progman = FindWindowW(L"Progman", nullptr);
    if (!progman) return false;
    DWORD_PTR res;
    // Ask Explorer to make the layer between the wallpaper and the icons.
    SendMessageTimeoutW(progman, 0x052C, 0xD, 1, SMTO_NORMAL, 1000, &res);
    SendMessageTimeoutW(progman, 0x052C, 0, 0, SMTO_NORMAL, 1000, &res);
    HWND defInProgman = FindWindowExW(progman, nullptr, L"SHELLDLL_DefView", nullptr);
    HWND workerInProgman = FindWindowExW(progman, nullptr, L"WorkerW", nullptr);
    bool modern = defInProgman && workerInProgman;
    if (mode == L"modern") modern = true;
    else if (mode == L"classic") modern = false;
    if (!modern)
    {
        HWND worker = nullptr;
        EnumWindows(FindIconWorker, (LPARAM)&worker);
        if (worker)
        {
            ShowWindow(worker, SW_SHOWNA);
            out = { worker, nullptr, false };
            return true;
        }
        if (mode == L"classic") return false;
    }
    if (!defInProgman) return false;
    out = { progman, defInProgman, true };
    return true;
}

// ============================================================================================ one screen
struct Screen
{
    wstring device;
    RECT bounds;
    bool primary;
};

static BOOL CALLBACK AddMonitor(HMONITOR m, HDC, LPRECT, LPARAM l)
{
    MONITORINFOEXW mi;
    mi.cbSize = sizeof(mi);
    if (GetMonitorInfoW(m, &mi)) ((std::vector<Screen>*)l)->push_back({ mi.szDevice, mi.rcMonitor, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0 });
    return TRUE;
}

static std::vector<Screen> Screens()
{
    std::vector<Screen> s;
    EnumDisplayMonitors(nullptr, nullptr, AddMonitor, (LPARAM)&s);
    return s;
}

static const wchar_t* kHostClass = L"LiteWallPlayerVideo";

struct Host
{
    Screen screen;
    wstring video;
    HWND hwnd = nullptr;
    SharedVideo* shared = nullptr;
    bool paused = false;
    bool pausedKnown = false;
};

static LRESULT CALLBACK HostProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    switch (m)
    {
    case WM_ERASEBKGND: return 1;   // the video covers the window; painting black would flash
    case WM_NCHITTEST: return HTTRANSPARENT;
    case WM_PAINT:
    {
        PAINTSTRUCT ps;
        BeginPaint(h, &ps);
        EndPaint(h, &ps);
        Host* host = (Host*)GetWindowLongPtrW(h, GWLP_USERDATA);
        if (host && host->shared) host->shared->Redraw(host);
        return 0;
    }
    }
    return DefWindowProcW(h, m, w, l);
}

// ============================================================================================ the player
static const UINT WM_RELOAD = WM_APP + 1, WM_USERPAUSE = WM_APP + 2, WM_CLOSEPLAYER = WM_APP + 3;

class Player
{
public:
    HWND control = nullptr;
    DWORD parentPid = 0;
    HANDLE parentProcess = nullptr;
    int exitCode = 0;

    void Start()
    {
        Rebuild();
        SetTimer(control, 1, 1500, nullptr);        // pause rules, faults, LiteWall still running
        SetTimer(control, 2, 60 * 1000, nullptr);   // first resource reading after a minute
    }

    // While the output test runs, every screen uses the method being tried.
    bool testing = false;
    Output testOutput = Output::Auto;
    bool testLayered = false;

    void Rebuild()
    {
        StopAll();
        settings = Settings::Load();
        prefs = PlayerPrefs::Load();
        auto screens = Screens();
        std::vector<std::pair<Screen, wstring>> wanted;
        for (auto& s : screens)
        {
            wstring v = settings.VideoFor(s.device);
            if (!v.empty() && FileExists(v)) wanted.push_back({ s, v });
        }
        if (wanted.empty()) { Log(L"No video set."); return; }

        DesktopInfo desk;
        if (!FindDesktop(settings.desktopMode, desk))
        {
            if (attachRetries++ < 20) { SetTimer(control, 3, 3000, nullptr); return; }
            Log(L"The desktop couldn't be found; stopping.");
            Quit(2);
            return;
        }
        attachRetries = 0;

        std::map<wstring, SharedVideo*> decoders;
        for (auto& w : wanted)
        {
            VideoOptions o = settings.OptionsFor(w.second);
            auto host = std::make_unique<Host>();
            host->screen = w.first;
            host->video = w.second;
            if (!CreateHostWindow(*host, desk)) continue;
            wstring key = Lower(o.file);
            SharedVideo* sv = nullptr;
            auto it = decoders.find(key);
            if (it != decoders.end()) sv = it->second;
            else
            {
                try { sv = new SharedVideo(o.file, o); decoders[key] = sv; shared.push_back(sv); }
                catch (const Failure& f) { Log(L"The video couldn't start: " + f.what + L" " + Hex(f.hr)); }
            }
            if (!sv) { DestroyWindow(host->hwnd); continue; }
            try { sv->AddTarget(host.get(), host->hwnd, testing ? testOutput : prefs.output); host->shared = sv; }
            catch (const Failure& f) { Log(L"This screen couldn't show the video: " + f.what + L" " + Hex(f.hr)); DestroyWindow(host->hwnd); continue; }
            hosts.push_back(std::move(host));
        }
        bool failed = false;
        for (auto* sv : shared)
        {
            try { sv->Begin(); }
            catch (const Failure& f) { Log(L"The video couldn't start: " + f.what + L" " + Hex(f.hr)); failed = true; }
        }
        if (failed) { Fault(); return; }
        Watch();
    }

    int Finish(int code)
    {
        testing = false;
        StopAll();
        exitCode = code;
        return code;
    }

    void Pump(DWORD ms)
    {
        ULONGLONG until = GetTickCount64() + ms;
        MSG msg;
        while (GetTickCount64() < until)
        {
            while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) { TranslateMessage(&msg); DispatchMessageW(&msg); }
            Sleep(10);
        }
    }

    void StopAll()
    {
        for (auto* sv : shared) delete sv;   // stops its thread first
        shared.clear();
        for (auto& h : hosts) if (h->hwnd) DestroyWindow(h->hwnd);
        hosts.clear();
    }

    void SetUserPause(bool p) { userPause = p; Watch(); }

    // Tries each way of drawing the video and asks which one moves. Exit code: 10 = found one and the user wants
    // the C++ player from now on, 11 = found one, 12 = none worked or the test was stopped.
    int RunOutputTest()
    {
        KillTimer(control, 1); KillTimer(control, 2); KillTimer(control, 3);
        DesktopInfo desk;
        settings = Settings::Load();
        bool modern = FindDesktop(settings.desktopMode, desk) && desk.modern;
        struct Way { Output o; bool layered; const wchar_t* name; };
        std::vector<Way> ways = { { Output::Dxgi, false, L"DXGI" }, { Output::D3d9, false, L"Direct3D 9" }, { Output::Gdi, false, L"GDI" } };
        if (modern)
        {
            ways.push_back({ Output::D3d9, true, L"Direct3D 9, layered window" });
            ways.push_back({ Output::Gdi, true, L"GDI, layered window" });
            ways.push_back({ Output::Dxgi, true, L"DXGI, layered window" });
        }
        Log(L"Output test started (" + std::to_wstring(ways.size()) + L" ways to try).");
        wstring intro = L"LiteWall will try " + std::to_wstring(ways.size()) + L" ways of drawing your wallpaper, 8 seconds each, and ask after each one whether the video was moving.\n\n"
            L"After you press OK, show your desktop (press Windows+D) and watch the wallpaper.";
        if (MessageBoxW(nullptr, intro.c_str(), L"LiteWall - find the best way to show the video", MB_OKCANCEL | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND) != IDOK)
            return Finish(12);
        for (size_t i = 0; i < ways.size(); i++)
        {
            testing = true;
            testOutput = ways[i].o;
            testLayered = ways[i].layered;
            Rebuild();
            for (auto* sv : shared) sv->SetPausedAll(false);
            Pump(8000);
            wchar_t q[300];
            swprintf(q, 300, L"Try %d of %d (%s):\n\nWas the video MOVING on your screens just now?\n\nYes = it played smoothly\nNo = still picture, black, or nothing changed\nCancel = stop testing",
                (int)i + 1, (int)ways.size(), ways[i].name);
            int answer = MessageBoxW(nullptr, q, L"LiteWall - find the best way to show the video", MB_YESNOCANCEL | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND);
            Log(wstring(L"Output test: ") + ways[i].name + L" -> " + (answer == IDYES ? L"moving" : answer == IDNO ? L"not moving" : L"stopped"));
            if (answer == IDCANCEL) break;
            if (answer == IDYES)
            {
                prefs.output = ways[i].o;
                prefs.layered = ways[i].layered ? 1 : 0;
                prefs.Save();
                testing = false;
                int use = MessageBoxW(nullptr, L"Found one that works, and saved it.\n\nUse the new C++ video player from now on? (You can change this in Options.)",
                    L"LiteWall", MB_YESNO | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);
                return Finish(use == IDYES ? 10 : 11);
            }
        }
        testing = false;
        MessageBoxW(nullptr, L"None of them worked on this PC, so LiteWall will keep using its own player. Your log has the details for Claude.",
            L"LiteWall", MB_OK | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);
        return Finish(12);
    }

    void OnTimer(UINT_PTR id)
    {
        if (id == 1)
        {
            if (parentProcess && WaitForSingleObject(parentProcess, 0) == WAIT_OBJECT_0) { Log(L"LiteWall has closed, so the player is closing too."); Quit(0); return; }
            Watch();
        }
        else if (id == 2)
        {
            KillTimer(control, 2);
            SetTimer(control, 2, 5 * 60 * 1000, nullptr);
            LogResources();
        }
        else if (id == 3) { KillTimer(control, 3); Rebuild(); }
    }

    void OnSession(WPARAM code)
    {
        if (code == WTS_SESSION_LOCK || code == WTS_CONSOLE_DISCONNECT) locked = true;
        else if (code == WTS_SESSION_UNLOCK || code == WTS_CONSOLE_CONNECT) locked = false;
        Watch();
    }

    void ScheduleRebuild(UINT ms) { SetTimer(control, 3, ms, nullptr); }

    void Quit(int code)
    {
        exitCode = code;
        StopAll();
        PostQuitMessage(code);
    }

private:
    Settings settings;
    PlayerPrefs prefs;
    std::vector<std::unique_ptr<Host>> hosts;
    std::vector<SharedVideo*> shared;
    int attachRetries = 0;
    bool userPause = false, locked = false;
    std::vector<ULONGLONG> faults;
    ULONGLONG started = GetTickCount64();

    bool CreateHostWindow(Host& h, const DesktopInfo& d)
    {
        RECT pr;
        GetWindowRect(d.parent, &pr);
        int x = h.screen.bounds.left - pr.left, y = h.screen.bounds.top - pr.top;
        int w = h.screen.bounds.right - h.screen.bounds.left, hh = h.screen.bounds.bottom - h.screen.bounds.top;
        DWORD ex = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        h.hwnd = CreateWindowExW(ex, kHostClass, L"LiteWall video", WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            x, y, w, hh, d.parent, nullptr, GetModuleHandleW(nullptr), nullptr);
        if (!h.hwnd) { Log(L"Couldn't create the video window (" + std::to_wstring(GetLastError()) + L")."); return false; }
        SetWindowLongPtrW(h.hwnd, GWLP_USERDATA, (LONG_PTR)&h);
        bool layered = testing ? testLayered : prefs.layered != -1 ? prefs.layered == 1 : settings.modernLayered;
        if (d.modern && layered)
        {
            SetWindowLongPtrW(h.hwnd, GWL_EXSTYLE, GetWindowLongPtrW(h.hwnd, GWL_EXSTYLE) | WS_EX_LAYERED);
            SetLayeredWindowAttributes(h.hwnd, 0, 255, LWA_ALPHA);
        }
        SetWindowPos(h.hwnd, d.modern ? d.defView : HWND_TOP, x, y, w, hh, SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED);
        return true;
    }

    // Which screens have a fullscreen or maximised app in front (by LiteWall's rules).
    std::set<wstring> CoveredScreens()
    {
        std::set<wstring> set;
        if (!settings.pauseFullscreen && !settings.pauseMaximized) return set;
        HWND fg = GetForegroundWindow();
        if (!fg) return set;
        wchar_t cls[256] = {};
        GetClassNameW(fg, cls, 256);
        wstring c = cls;
        if (c == L"Progman" || c == L"WorkerW" || c == L"Shell_TrayWnd" || c == L"Shell_SecondaryTrayWnd") return set;
        DWORD pid = 0;
        GetWindowThreadProcessId(fg, &pid);
        if (pid == GetCurrentProcessId() || pid == parentPid) return set;   // LiteWall's own windows
        HMONITOR mon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
        MONITORINFOEXW mi;
        mi.cbSize = sizeof(mi);
        RECT r;
        if (!GetMonitorInfoW(mon, &mi) || !GetWindowRect(fg, &r)) return set;
        bool fullscreen = r.left <= mi.rcMonitor.left && r.top <= mi.rcMonitor.top && r.right >= mi.rcMonitor.right && r.bottom >= mi.rcMonitor.bottom;
        bool maximized = IsZoomed(fg) != 0;
        if ((settings.pauseFullscreen && fullscreen) || (settings.pauseMaximized && (maximized || fullscreen))) set.insert(Lower(mi.szDevice));
        return set;
    }

    void Watch()
    {
        for (auto* sv : shared)
        {
            if (sv->faulted) { Fault(); return; }
            // Playing for 20 seconds without a single frame: something is wrong.
            if (sv->frames == 0 && sv->Playing() && sv->beganAt && GetTickCount64() - sv->beganAt > 20000)
            {
                Log(L"The video hasn't shown a frame in 20 seconds.");
                Fault();
                return;
            }
        }
        SYSTEM_POWER_STATUS ps;
        bool onBattery = settings.pauseBattery && GetSystemPowerStatus(&ps) && ps.ACLineStatus == 0;
        auto covered = CoveredScreens();
        for (auto& h : hosts)
        {
            bool p = userPause || locked || onBattery || covered.count(Lower(h->screen.device)) > 0;
            if (!h->pausedKnown || h->paused != p)
            {
                h->paused = p;
                h->pausedKnown = true;
                if (h->shared) h->shared->SetPaused(h.get(), p);
            }
        }
    }

    // A decoder stopped: start again, but give up after three failures in ten minutes (LiteWall then takes over).
    void Fault()
    {
        ULONGLONG now = GetTickCount64();
        faults.push_back(now);
        int recent = 0;
        for (auto t : faults) if (now - t < 10 * 60 * 1000) recent++;
        StopAll();
        if (recent >= 3) { Log(L"The video failed three times in ten minutes; handing back to LiteWall."); Quit(3); return; }
        ScheduleRebuild(2000);
    }

    void LogResources()
    {
        PROCESS_MEMORY_COUNTERS_EX pm = {};
        pm.cb = sizeof(pm);
        GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS*)&pm, sizeof(pm));
        bool anyPaused = false;
        for (auto& h : hosts) if (h->paused) anyPaused = true;
        wchar_t b[200];
        swprintf(b, 200, L"Resources: %llu MB private, %llu MB in RAM, %d screen(s)%s, running %llu min",
            (unsigned long long)pm.PrivateUsage / 1048576, (unsigned long long)pm.WorkingSetSize / 1048576, (int)hosts.size(),
            anyPaused ? L" (paused)" : L"", (unsigned long long)((GetTickCount64() - started) / 60000));
        wstring line = b;
        for (auto* sv : shared) line += L"; " + sv->Stats();
        Log(line);
    }
};

static Player* g_player = nullptr;
static UINT g_taskbarCreated = 0;

static LRESULT CALLBACK ControlProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (g_player)
    {
        if (m == WM_RELOAD) { g_player->Rebuild(); return 0; }
        if (m == WM_USERPAUSE) { g_player->SetUserPause(w != 0); return 0; }
        if (m == WM_CLOSEPLAYER) { g_player->Quit(0); return 0; }
        if (m == WM_TIMER) { g_player->OnTimer(w); return 0; }
        if (m == WM_WTSSESSION_CHANGE) { g_player->OnSession(w); return 0; }
        if (m == WM_DISPLAYCHANGE) { g_player->ScheduleRebuild(1500); return 0; }
        if (m == g_taskbarCreated && m != 0) { Log(L"Explorer restarted; reattaching."); g_player->ScheduleRebuild(2500); return 0; }
    }
    return DefWindowProcW(h, m, w, l);
}

// ============================================================================================ self-test
// LiteWallPlayer.exe --engine-test video.mp4 result.txt: plays into two test windows (plain and layered).
static int SelfTest(const wstring& video, const wstring& resultPath)
{
    wstring out;
    auto say = [&](const wstring& s) { out += s + L"\r\n"; };
    try
    {
        VideoOptions o;
        o.file = video;
        SharedVideo sv(video, o);
        say(L"engine: created");
        HWND w[3];
        // LITEWALL_TEST_D3D9: like Tom's PC (three 1920x1080 layered windows drawn with Direct3D 9).
        bool likeTom = EnvIs1(L"LITEWALL_TEST_D3D9");
        for (int i = 0; i < 3; i++)
        {
            // otherwise: plain (DXGI), layered (GDI), layered (Direct3D 9)
            w[i] = CreateWindowExW(WS_EX_TOPMOST | (i >= 1 || likeTom ? WS_EX_LAYERED : 0), kHostClass, L"test", WS_POPUP | WS_VISIBLE,
                20 + i * 340, 20, likeTom ? 1920 : 320, likeTom ? 1080 : 180, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
            if (i >= 1 || likeTom) SetLayeredWindowAttributes(w[i], 0, 255, LWA_ALPHA);
            sv.AddTarget((void*)(INT_PTR)(i + 1), w[i], i == 2 || likeTom ? Output::D3d9 : Output::Auto);
        }
        sv.Begin();
        unsigned long long memMin = ~0ULL, memMax = 0;
        bool sampling = false;
        auto pump = [&](DWORD ms)
        {
            ULONGLONG until = GetTickCount64() + ms, nextSample = 0;
            MSG msg;
            while (GetTickCount64() < until)
            {
                while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) { TranslateMessage(&msg); DispatchMessageW(&msg); }
                if (sampling && GetTickCount64() >= nextSample)
                {
                    PROCESS_MEMORY_COUNTERS_EX m = {};
                    m.cb = sizeof(m);
                    GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS*)&m, sizeof(m));
                    memMin = std::min<unsigned long long>(memMin, m.PrivateUsage);
                    memMax = std::max<unsigned long long>(memMax, m.PrivateUsage);
                    nextSample = GetTickCount64() + 100;
                }
                Sleep(10);
            }
        };
        pump(2000);
        int f0 = sv.frames;
        sampling = true;
        FILETIME a, b, k0, u0, k1, u1;
        GetProcessTimes(GetCurrentProcess(), &a, &b, &k0, &u0);
        pump(11000);
        GetProcessTimes(GetCurrentProcess(), &a, &b, &k1, &u1);
        auto ft = [](FILETIME f) { return ((unsigned long long)f.dwHighDateTime << 32 | f.dwLowDateTime) / 10000.0; };
        SYSTEM_INFO si;
        GetSystemInfo(&si);
        double cpu = (ft(k1) - ft(k0) + ft(u1) - ft(u0)) / 11000.0 / si.dwNumberOfProcessors * 100;
        PROCESS_MEMORY_COUNTERS_EX pm = {};
        pm.cb = sizeof(pm);
        GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS*)&pm, sizeof(pm));
        wchar_t buf[300];
        swprintf(buf, 300, L"steady rate: %.1f frames/s, CPU %.1f%% of the PC, memory %llu MB private", (sv.frames - f0) / 11.0, cpu,
            (unsigned long long)pm.PrivateUsage / 1048576);
        say(buf);
        say(L"stats: " + sv.Stats() + (sv.faulted ? L" (faulted)" : L""));
        swprintf(buf, 300, L"memory over the run: lowest %llu MB, highest %llu MB", memMin / 1048576, memMax / 1048576);
        say(buf);
        sv.Stop();
        for (auto h : w) DestroyWindow(h);
    }
    catch (const Failure& f) { say(L"FAILED: " + f.what + L" " + Hex(f.hr)); }
    std::string data = ToUtf8(out);
    HANDLE f = CreateFileW(resultPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (f != INVALID_HANDLE_VALUE) { DWORD wr; WriteFile(f, data.data(), (DWORD)data.size(), &wr, nullptr); CloseHandle(f); }
    return 0;
}

// ============================================================================================ tools for LiteWall
// Progress and results go to standard output (LiteWall reads them), one line at a time.
static void Say(const std::string& line)
{
    HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    if (!out || out == INVALID_HANDLE_VALUE) return;
    std::string l = line + "\n";
    DWORD w;
    WriteFile(out, l.data(), (DWORD)l.size(), &w, nullptr);
}

// --probe video: "duration <seconds> <width> <height>"
static int Probe(const wstring& file)
{
    if (FAILED(MFStartup(MF_VERSION, MFSTARTUP_FULL))) { Say("error Media Foundation isn't available"); return 1; }
    IMFSourceReader* r = nullptr;
    int code = 1;
    if (SUCCEEDED(MFCreateSourceReaderFromURL(file.c_str(), nullptr, &r)))
    {
        PROPVARIANT v;
        PropVariantInit(&v);
        double secs = 0;
        if (SUCCEEDED(r->GetPresentationAttribute((DWORD)MF_SOURCE_READER_MEDIASOURCE, MF_PD_DURATION, &v))) secs = v.uhVal.QuadPart / 1e7;
        PropVariantClear(&v);
        UINT32 w = 0, h = 0;
        IMFMediaType* t = nullptr;
        if (SUCCEEDED(r->GetNativeMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &t))) { MFGetAttributeSize(t, MF_MT_FRAME_SIZE, &w, &h); t->Release(); }
        char b[120];
        snprintf(b, sizeof(b), "duration %.3f %u %u", secs, w, h);
        Say(b);
        r->Release();
        code = 0;
    }
    else Say("error the video couldn't be opened");
    MFShutdown();
    return code;
}

// --repeat source dest times: writes the clip end to end `times` times into a new MP4, copying the compressed video
// and sound as they are (no re-encoding, so no loss of quality). Prints "progress <0-100>", then "done" or "error ...".
static int Repeat(const wstring& src, const wstring& dst, int times)
{
    if (FAILED(MFStartup(MF_VERSION, MFSTARTUP_FULL))) { Say("error Media Foundation isn't available"); return 1; }
    IMFSourceReader* r = nullptr;
    IMFSinkWriter* w = nullptr;
    wstring part = dst + L".part.mp4";
    std::string err;
    try
    {
        Check(MFCreateSourceReaderFromURL(src.c_str(), nullptr, &r), L"open the video");
        PROPVARIANT v;
        PropVariantInit(&v);
        Check(r->GetPresentationAttribute((DWORD)MF_SOURCE_READER_MEDIASOURCE, MF_PD_DURATION, &v), L"read its length");
        double total = std::max(1.0, (double)v.uhVal.QuadPart);
        PropVariantClear(&v);

        DeleteFileW(part.c_str());
        IMFAttributes* wa = nullptr;
        MFCreateAttributes(&wa, 1);
        wa->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);
        HRESULT hr = MFCreateSinkWriterFromURL(part.c_str(), nullptr, wa, &w);
        wa->Release();
        Check(hr, L"create the new file");

        // Copy the video, and the sound if MP4 can hold it as it is.
        std::map<DWORD, DWORD> map;   // reader stream -> writer stream
        bool video = false;
        for (DWORD i = 0;; i++)
        {
            IMFMediaType* t = nullptr;
            hr = r->GetNativeMediaType(i, 0, &t);
            if (hr == MF_E_INVALIDSTREAMNUMBER) break;
            if (FAILED(hr)) continue;
            GUID major = {}, sub = {};
            t->GetGUID(MF_MT_MAJOR_TYPE, &major);
            t->GetGUID(MF_MT_SUBTYPE, &sub);
            bool ok = (major == MFMediaType_Video && (sub == MFVideoFormat_H264 || sub == MFVideoFormat_HEVC))
                || (major == MFMediaType_Audio && (sub == MFAudioFormat_AAC || sub == MFAudioFormat_MP3));
            if (major == MFMediaType_Video && !ok) { t->Release(); throw Failure{ L"only H.264 and HEVC videos (most MP4s) can be repeated without re-encoding", E_NOTIMPL }; }
            r->SetStreamSelection(i, ok);
            if (ok)
            {
                DWORD out = 0;
                Check(w->AddStream(t, &out), L"add a stream");
                Check(w->SetInputMediaType(out, t, nullptr), L"set up a stream");
                map[i] = out;
                if (major == MFMediaType_Video) video = true;
            }
            t->Release();
        }
        if (!video) throw Failure{ L"no video found", E_FAIL };
        Check(w->BeginWriting(), L"start writing");

        LONGLONG offset = 0;
        int lastPct = -1;
        for (int n = 0; n < times; n++)
        {
            if (n > 0)
            {
                // A fresh reader for each copy (more dependable than seeking back to the start).
                r->Release(); r = nullptr;
                Check(MFCreateSourceReaderFromURL(src.c_str(), nullptr, &r), L"open the video again");
                for (DWORD i = 0;; i++)
                {
                    IMFMediaType* t = nullptr;
                    HRESULT h2 = r->GetNativeMediaType(i, 0, &t);
                    if (h2 == MF_E_INVALIDSTREAMNUMBER) break;
                    if (SUCCEEDED(h2)) t->Release();
                    r->SetStreamSelection(i, map.count(i) > 0);
                }
            }
            LONGLONG end = 0;
            std::map<DWORD, int> counts;
            std::set<DWORD> ended;
            while (ended.size() < map.size())
            {
                DWORD stream = 0, flags = 0;
                LONGLONG ts = 0;
                IMFSample* sample = nullptr;
                Check(r->ReadSample((DWORD)MF_SOURCE_READER_ANY_STREAM, 0, &stream, &flags, &ts, &sample), L"read the video");
                if (flags & MF_SOURCE_READERF_ENDOFSTREAM) ended.insert(stream);
                if (!sample) continue;
                auto it = map.find(stream);
                if (it != map.end())
                {
                    LONGLONG dur = 0;
                    sample->GetSampleDuration(&dur);
                    if (ts + dur > end) end = ts + dur;
                    counts[stream]++;
                    sample->SetSampleTime(ts + offset);
                    // Videos with B-frames also carry a decode time; it has to move along with the presentation time.
                    UINT64 dts = 0;
                    if (SUCCEEDED(sample->GetUINT64(MFSampleExtension_DecodeTimestamp, &dts))) sample->SetUINT64(MFSampleExtension_DecodeTimestamp, dts + offset);
                    sample->SetUINT32(MFSampleExtension_Discontinuity, FALSE);
                    hr = w->WriteSample(it->second, sample);
                    if (FAILED(hr)) { sample->Release(); Check(hr, L"write the video"); }
                    int pct = (int)std::min(99.0, (n + std::min(1.0, ts / total)) * 100.0 / times);
                    if (pct != lastPct) { lastPct = pct; Say("progress " + std::to_string(pct)); }
                }
                sample->Release();
            }
            std::string info = "info copy " + std::to_string(n + 1) + ":";
            for (auto& c : counts) info += " stream " + std::to_string(c.first) + " " + std::to_string(c.second) + " samples";
            Say(info);
            offset += end;   // the next copy starts where this one ended
        }
        Check(w->Finalize(), L"finish the file");
        w->Release(); w = nullptr;
        r->Release(); r = nullptr;
        DeleteFileW(dst.c_str());
        if (!MoveFileW(part.c_str(), dst.c_str())) throw Failure{ L"rename the finished file", HRESULT_FROM_WIN32(GetLastError()) };
        Say("progress 100");
        Say("done");
    }
    catch (const Failure& f)
    {
        err = ToUtf8(f.what) + (f.hr == E_NOTIMPL || f.hr == E_FAIL ? "" : " (" + ToUtf8(Hex(f.hr)) + ")");
    }
    if (w) w->Release();
    if (r) r->Release();
    MFShutdown();
    if (!err.empty()) { DeleteFileW(part.c_str()); Say("error " + err); return 1; }
    return 0;
}

// ============================================================================================ start
static void MakeDpiAware()
{
    typedef BOOL(WINAPI* SetCtx)(HANDLE);
    auto fn = (SetCtx)GetProcAddress(GetModuleHandleW(L"user32.dll"), "SetProcessDpiAwarenessContext");
    if (fn && fn((HANDLE)-4)) return;   // per-monitor v2, the same as LiteWall
    SetProcessDPIAware();
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, LPWSTR, int)
{
    MakeDpiAware();
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    WNDCLASSW hc = {};
    hc.lpfnWndProc = HostProc;
    hc.hInstance = inst;
    hc.lpszClassName = kHostClass;
    hc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    RegisterClassW(&hc);

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argc >= 4 && wcscmp(argv[1], L"--engine-test") == 0) return SelfTest(argv[2], argv[3]);
    if (argc >= 3 && wcscmp(argv[1], L"--probe") == 0) return Probe(argv[2]);
    if (argc >= 5 && wcscmp(argv[1], L"--repeat") == 0) return Repeat(argv[2], argv[3], std::max(2, std::min(50, _wtoi(argv[4]))));

    DWORD parentPid = 0;
    for (int i = 1; i + 1 < argc; i++) if (wcscmp(argv[i], L"--parent") == 0) parentPid = (DWORD)_wtoi(argv[i + 1]);

    HANDLE single = CreateMutexW(nullptr, TRUE, L"LiteWallPlayer_SingleInstance_v1");
    if (GetLastError() == ERROR_ALREADY_EXISTS) return 4;

    WNDCLASSW cc = {};
    cc.lpfnWndProc = ControlProc;
    cc.hInstance = inst;
    cc.lpszClassName = L"LiteWallPlayerControl";
    RegisterClassW(&cc);
    // A hidden top-level window (not message-only) so it hears broadcasts such as "Explorer restarted".
    HWND control = CreateWindowExW(WS_EX_TOOLWINDOW, cc.lpszClassName, L"LiteWall player", WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, inst, nullptr);
    g_taskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");
    WTSRegisterSessionNotification(control, NOTIFY_FOR_THIS_SESSION);

    Player player;
    g_player = &player;
    player.control = control;
    player.parentPid = parentPid;
    if (parentPid) player.parentProcess = OpenProcess(SYNCHRONIZE, FALSE, parentPid);
    Log(wstring(L"LiteWall player ") + kVersion + L" (C++) starting.");
    for (int i = 1; i < argc; i++)
        if (wcscmp(argv[i], L"--output-test") == 0)
        {
            int code = player.RunOutputTest();
            g_player = nullptr;
            WTSUnRegisterSessionNotification(control);
            DestroyWindow(control);
            Log(L"Output test finished (code " + std::to_wstring(code) + L").");
            CoUninitialize();
            ReleaseMutex(single);
            return code;
        }
    player.Start();

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) { TranslateMessage(&msg); DispatchMessageW(&msg); }

    player.StopAll();
    g_player = nullptr;
    WTSUnRegisterSessionNotification(control);
    DestroyWindow(control);
    if (player.parentProcess) CloseHandle(player.parentProcess);
    Log(L"LiteWall player closed" + wstring(player.exitCode ? L" (code " + std::to_wstring(player.exitCode) + L")." : L"."));
    CoUninitialize();
    ReleaseMutex(single);
    return player.exitCode;
}
