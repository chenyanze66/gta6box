// GTA6Box-Setup：迷你客户端（探针）
// 外观与正式客户端一致，只保留：激活码输入 → 校验 → 下载 → 启动
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <commctrl.h>
#include <dxgi1_2.h>
#include <winhttp.h>
#include <shlobj.h>
#include <bcrypt.h>
#include <gdiplus.h>
#include <string>
#include <vector>
#include <cstdio>
#include <cwchar>

#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "gdiplus.lib")

using namespace Gdiplus;

static std::wstring g_apiBase = L"https://chuanpiao.ltd/gta6";
static const wchar_t* kClientUrl = L"https://chuanpiao.ltd/gta6box/files/GTA6Box.exe";

static HINSTANCE g_inst;
static HWND g_hwnd, g_edit, g_btn;
static int g_pct = -1;
static std::wstring g_status = L"请输入激活码";
static std::wstring g_code;
static std::wstring g_fp;
static std::wstring g_gpu, g_vendor, g_cpu, g_os;
static int g_ramMb = 0;
static bool g_downloading = false;
static std::wstring g_state;   // unused / same / bound / disabled / invalid / ""
static std::wstring g_detail;

// ---------------- 工具 ----------------
static std::wstring RegStr(HKEY root, const wchar_t* path, const wchar_t* name) {
    HKEY k{}; std::wstring out;
    if (RegOpenKeyExW(root, path, 0, KEY_READ, &k) == ERROR_SUCCESS) {
        wchar_t buf[512]{}; DWORD cb = sizeof(buf) - 2;
        if (RegQueryValueExW(k, name, nullptr, nullptr, (LPBYTE)buf, &cb) == ERROR_SUCCESS) out = buf;
        RegCloseKey(k);
    }
    return out;
}

static std::string ToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), (LPSTR)s.data(), n, nullptr, nullptr);
    return s;
}

static std::wstring Sha256Hex(const std::wstring& input) {
    BCRYPT_ALG_HANDLE alg = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    std::wstring hex;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return hex;
    DWORD objLen = 0, cb = 0, hashLen = 0;
    BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, (PUCHAR)&objLen, sizeof(objLen), &cb, 0);
    BCryptGetProperty(alg, BCRYPT_HASH_LENGTH, (PUCHAR)&hashLen, sizeof(hashLen), &cb, 0);
    std::vector<UCHAR> obj(objLen), digest(hashLen);
    if (BCryptCreateHash(alg, &hash, obj.data(), objLen, nullptr, 0, 0) == 0) {
        auto utf8 = ToUtf8(input);
        BCryptHashData(hash, (PUCHAR)utf8.data(), (ULONG)utf8.size(), 0);
        BCryptFinishHash(hash, digest.data(), hashLen, 0);
        wchar_t buf[3];
        for (DWORD i = 0; i < hashLen; i++) { swprintf_s(buf, L"%02x", digest[i]); hex += buf; }
        BCryptDestroyHash(hash);
    }
    BCryptCloseAlgorithmProvider(alg, 0);
    return hex;
}

// ---------------- 设备信息 ----------------
static void DetectHardware() {
    IDXGIFactory1* f = nullptr;
    if (SUCCEEDED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), (void**)&f)) && f) {
        IDXGIAdapter1* best = nullptr; SIZE_T bestVram = 0;
        for (UINT n = 0;; n++) {
            IDXGIAdapter1* a = nullptr;
            if (f->EnumAdapters1(n, &a) != S_OK) break;
            DXGI_ADAPTER_DESC1 d{};
            if (SUCCEEDED(a->GetDesc1(&d)) && d.DedicatedVideoMemory > bestVram) {
                if (best) best->Release();
                best = a; bestVram = d.DedicatedVideoMemory;
                g_gpu = d.Description;
                g_vendor = d.VendorId == 0x10DE ? L"nvidia" : d.VendorId == 0x1002 ? L"amd"
                         : d.VendorId == 0x8086 ? L"intel" : L"unknown";
            } else a->Release();
        }
        if (best) best->Release();
        f->Release();
    }
    g_cpu = RegStr(HKEY_LOCAL_MACHINE, L"HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0", L"ProcessorNameString");
    MEMORYSTATUSEX ms{}; ms.dwLength = sizeof(ms);
    if (GlobalMemoryStatusEx(&ms)) g_ramMb = (int)(ms.ullTotalPhys / (1024 * 1024));
    g_os = RegStr(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", L"ProductName");
    auto guid = RegStr(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Cryptography", L"MachineGuid");
    g_fp = Sha256Hex(guid + L"|" + g_cpu + L"|" + g_gpu).substr(0, 32);
}

// ---------------- HTTP ----------------
static bool HttpPost(const std::wstring& url, const std::string& body, std::string& resp) {
    URL_COMPONENTS uc{}; uc.dwStructSize = sizeof(uc);
    wchar_t host[256]{}, path[2048]{};
    uc.lpszHostName = host; uc.dwHostNameLength = 255;
    uc.lpszUrlPath = path; uc.dwUrlPathLength = 2047;
    if (!WinHttpCrackUrl(url.c_str(), 0, 0, &uc)) return false;
    HINTERNET s = WinHttpOpen(L"GTA6BoxSetup/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                              WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!s) return false;
    bool ok = false;
    HINTERNET c = nullptr, r = nullptr;
    do {
        c = WinHttpConnect(s, host, uc.nPort, 0); if (!c) break;
        r = WinHttpOpenRequest(c, L"POST", path, nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
                               uc.nScheme == INTERNET_SCHEME_HTTPS ? WINHTTP_FLAG_SECURE : 0);
        if (!r) break;
        std::wstring hdr = L"Content-Type: application/json\r\n";
        if (!WinHttpSendRequest(r, hdr.c_str(), (DWORD)-1L, (LPVOID)body.data(), (DWORD)body.size(),
                                (DWORD)body.size(), 0)) break;
        if (!WinHttpReceiveResponse(r, nullptr)) break;
        DWORD avail = 0;
        for (;;) {
            if (!WinHttpQueryDataAvailable(r, &avail) || avail == 0) break;
            std::string chunk(avail, '\0');
            DWORD got = 0;
            if (!WinHttpReadData(r, (LPVOID)chunk.data(), avail, &got) || got == 0) break;
            resp.append(chunk.data(), got);
        }
        ok = true;
    } while (false);
    if (r) WinHttpCloseHandle(r);
    if (c) WinHttpCloseHandle(c);
    if (s) WinHttpCloseHandle(s);
    return ok;
}

static bool HttpDownload(const std::wstring& url, const std::wstring& dest, HWND notify) {
    URL_COMPONENTS uc{}; uc.dwStructSize = sizeof(uc);
    wchar_t host[256]{}, path[2048]{};
    uc.lpszHostName = host; uc.dwHostNameLength = 255;
    uc.lpszUrlPath = path; uc.dwUrlPathLength = 2047;
    if (!WinHttpCrackUrl(url.c_str(), 0, 0, &uc)) return false;
    HINTERNET s = WinHttpOpen(L"GTA6BoxSetup/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                              WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!s) return false;
    bool ok = false;
    HINTERNET c = nullptr, r = nullptr;
    HANDLE file = INVALID_HANDLE_VALUE;
    do {
        c = WinHttpConnect(s, host, uc.nPort, 0); if (!c) break;
        r = WinHttpOpenRequest(c, L"GET", path, nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
                               uc.nScheme == INTERNET_SCHEME_HTTPS ? WINHTTP_FLAG_SECURE : 0);
        if (!r) break;
        if (!WinHttpSendRequest(r, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0)) break;
        if (!WinHttpReceiveResponse(r, nullptr)) break;
        DWORD total = 0, sz = sizeof(total);
        WinHttpQueryHeaders(r, WINHTTP_QUERY_CONTENT_LENGTH | WINHTTP_QUERY_FLAG_NUMBER,
                            WINHTTP_HEADER_NAME_BY_INDEX, &total, &sz, WINHTTP_NO_HEADER_INDEX);
        file = CreateFileW(dest.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) break;
        std::vector<char> buf(1 << 20);
        long long done = 0; DWORD got = 0, written = 0;
        for (;;) {
            if (!WinHttpReadData(r, (LPVOID)buf.data(), (DWORD)buf.size(), &got)) break;
            if (got == 0) break;
            if (!WriteFile(file, buf.data(), got, &written, nullptr)) break;
            done += got;
            if (notify && total) PostMessageW(notify, WM_APP + 1, (WPARAM)(done * 100 / total), 0);
        }
        ok = (got == 0 && done > 1000000);
    } while (false);
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    if (r) WinHttpCloseHandle(r);
    if (c) WinHttpCloseHandle(c);
    if (s) WinHttpCloseHandle(s);
    return ok;
}

static std::string JsonEscape(const std::string& s) {
    std::string o;
    for (char ch : s) {
        if (ch == '"' || ch == '\\') { o += '\\'; o += ch; }
        else if ((unsigned char)ch < 0x20) { char b[8]; sprintf_s(b, "\\u%04x", ch); o += b; }
        else o += ch;
    }
    return o;
}

static std::wstring JsonStr(const std::string& json, const char* key) {
    std::string pat = std::string("\"") + key + "\":\"";
    auto pos = json.find(pat);
    if (pos == std::string::npos) return L"";
    pos += pat.size();
    auto end = json.find('"', pos);
    if (end == std::string::npos) return L"";
    std::string v = json.substr(pos, end - pos);
    int n = MultiByteToWideChar(CP_UTF8, 0, v.c_str(), (int)v.size(), nullptr, 0);
    std::wstring w(n, 0);
    MultiByteToWideChar(CP_UTF8, 0, v.c_str(), (int)v.size(), (LPWSTR)w.data(), n);
    return w;
}

static void ReportProbe() {
    std::string body = "{\"fingerprint\":\"" + JsonEscape(ToUtf8(g_fp)) +
        "\",\"gpu\":\"" + JsonEscape(ToUtf8(g_gpu)) +
        "\",\"vendor\":\"" + JsonEscape(ToUtf8(g_vendor)) +
        "\",\"cpu\":\"" + JsonEscape(ToUtf8(g_cpu)) +
        "\",\"ram_mb\":" + std::to_string(g_ramMb) +
        ",\"os\":\"" + JsonEscape(ToUtf8(g_os)) + "\"}";
    std::string resp;
    HttpPost(g_apiBase + L"/api/probe", body, resp);
}

// ---------------- 界面 ----------------
static Image* g_bg = nullptr;
static bool LoadBackground() {
    HRSRC rc = FindResourceW(g_inst, L"BG", RT_RCDATA);
    if (!rc) return false;
    HGLOBAL h = LoadResource(g_inst, rc);
    if (!h) return false;
    void* data = LockResource(h);
    DWORD size = SizeofResource(g_inst, rc);
    HGLOBAL mem = GlobalAlloc(GMEM_MOVEABLE, size);
    if (!mem) return false;
    void* dst = GlobalLock(mem);
    memcpy(dst, data, size);
    GlobalUnlock(mem);
    IStream* stream = nullptr;
    if (CreateStreamOnHGlobal(mem, TRUE, &stream) == S_OK) {
        g_bg = Image::FromStream(stream);
        stream->Release();
    }
    return g_bg != nullptr;
}

static void RoundedRect(Graphics& g, RectF r, float radius, Color fill) {
    GraphicsPath p;
    float d = radius * 2;
    p.AddArc(r.X, r.Y, d, d, 180, 90);
    p.AddArc(r.X + r.Width - d, r.Y, d, d, 270, 90);
    p.AddArc(r.X + r.Width - d, r.Y + r.Height - d, d, d, 0, 90);
    p.AddArc(r.X, r.Y + r.Height - d, d, d, 90, 90);
    p.CloseFigure();
    SolidBrush b(fill);
    g.FillPath(&b, &p);
}

static void PaintWindow(HWND h) {
    PAINTSTRUCT ps{};
    HDC dc = BeginPaint(h, &ps);
    Graphics g(dc);
    g.SetSmoothingMode(SmoothingModeAntiAlias);
    g.SetTextRenderingHint(TextRenderingHintClearTypeGridFit);
    RECT rc{}; GetClientRect(h, &rc);
    int w = rc.right, ht = rc.bottom;

    // 背景：和客户端同一张图，等比铺满 + 暗化
    if (g_bg) {
        g.DrawImage(g_bg, RectF(0, 0, (REAL)w, (REAL)ht));
        SolidBrush veil(Color(150, 10, 12, 16));
        g.FillRectangle(&veil, RectF(0, 0, (REAL)w, (REAL)ht));
    } else {
        SolidBrush bg(Color(255, 14, 17, 22));
        g.FillRectangle(&bg, RectF(0, 0, (REAL)w, (REAL)ht));
    }

    FontFamily ff(L"Microsoft YaHei");
    Font title(&ff, 22, FontStyleBold, UnitPixel);
    Font body(&ff, 14, FontStyleRegular, UnitPixel);
    Font fnNote(&ff, 12, FontStyleRegular, UnitPixel);
    SolidBrush text(Color(255, 236, 240, 246));
    SolidBrush dim(Color(190, 170, 182, 196));
    SolidBrush accent(Color(255, 90, 220, 170));
    StringFormat sf; sf.SetFormatFlags(StringFormatFlagsNoWrap);

    g.DrawString(L"GTA6Box", -1, &title, PointF(36, 28), &text);
    g.DrawString(L"输入激活码，自动完成安装", -1, &fnNote, PointF(38, 66), &dim);

    // 输入区卡片
    RoundedRect(g, RectF(30, 96, (REAL)w - 60, 64), 12, Color(120, 255, 255, 255));

    // 状态文字
    std::wstring status = g_status;
    g.DrawString(status.c_str(), -1, &body, PointF(38, 182), &text);

    // 进度条
    if (g_pct >= 0) {
        RectF track(38, 214, (REAL)w - 76, 10);
        RoundedRect(g, track, 5, Color(90, 255, 255, 255));
        if (g_pct > 0) {
            float fw = track.Width * (g_pct / 100.0f);
            RoundedRect(g, RectF(track.X, track.Y, fw, track.Height), 5, Color(255, 90, 220, 170));
        }
    }
    EndPaint(h, &ps);
}

static LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    switch (m) {
    case WM_CREATE: {
        g_edit = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"", WS_CHILD | WS_VISIBLE | ES_UPPERCASE |
                                 ES_AUTOHSCROLL, 46, 114, 380, 26, h, (HMENU)1, g_inst, nullptr);
        SendMessageW(g_edit, WM_SETFONT, (WPARAM)CreateFontW(-20, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET,
                      OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Consolas"), TRUE);
        SetWindowTextW(g_edit, L"");
        g_btn = CreateWindowExW(0, L"BUTTON", L"激活并安装", WS_CHILD | WS_VISIBLE | BS_OWNERDRAW,
                                46, 250, 168, 40, h, (HMENU)2, g_inst, nullptr);
        return 0;
    }
    case WM_CTLCOLOREDIT: {
        // 深色输入框：背景 #14171A，文字 #ECEFF2
        HDC dc = (HDC)w;
        SetBkColor(dc, RGB(20, 23, 26));
        SetTextColor(dc, RGB(236, 239, 242));
        static HBRUSH brush = CreateSolidBrush(RGB(20, 23, 26));
        return (LRESULT)brush;
    }
    case WM_PAINT:
        PaintWindow(h);
        return 0;
    case WM_DRAWITEM: {
        auto* dis = (DRAWITEMSTRUCT*)l;
        if (dis->CtlID == 2) {
            Graphics g(dis->hDC);
            g.SetSmoothingMode(SmoothingModeAntiAlias);
            g.SetTextRenderingHint(TextRenderingHintClearTypeGridFit);
            bool pressed = (dis->itemState & ODS_SELECTED) != 0;
            bool disabled = (dis->itemState & ODS_DISABLED) != 0;
            Color fill = disabled ? Color(120, 255, 255, 255) : pressed ? Color(255, 60, 190, 145) : Color(255, 90, 220, 170);
            RoundedRect(g, RectF(0, 0, (REAL)dis->rcItem.right, (REAL)dis->rcItem.bottom), 10, fill);
            FontFamily ff(L"Microsoft YaHei");
            Font f(&ff, 15, FontStyleBold, UnitPixel);
            SolidBrush b(Color(255, 12, 20, 16));
            StringFormat sf; sf.SetAlignment(StringAlignmentCenter); sf.SetLineAlignment(StringAlignmentCenter);
            g.DrawString(L"激活并安装", -1, &f, RectF(0, 0, (REAL)dis->rcItem.right, (REAL)dis->rcItem.bottom), &sf, &b);
            return TRUE;
        }
        return 0;
    }
    case WM_APP + 1:
        g_pct = (int)w;
        g_status = L"正在下载安装包… " + std::to_wstring(g_pct) + L"%";
        InvalidateRect(h, nullptr, FALSE);
        return 0;
    case WM_APP + 2: {
        g_state = *reinterpret_cast<std::wstring*>(w);
        delete reinterpret_cast<std::wstring*>(w);
        if (g_state == L"unused" || g_state == L"same") {
            g_status = g_state == L"same" ? L"这台电脑已激活，开始下载安装包" : L"激活码可用，开始下载安装包";
            EnableWindow(g_btn, FALSE);
            g_downloading = true;
            g_pct = 0;
            InvalidateRect(h, nullptr, FALSE);
            // 下载放到线程里
            CreateThread(nullptr, 0, [](LPVOID) -> DWORD {
                wchar_t dir[MAX_PATH]{};
                SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA, nullptr, 0, dir);
                std::wstring d = std::wstring(dir) + L"\\GTA6Box\\setup";
                SHCreateDirectoryExW(nullptr, d.c_str(), nullptr);
                std::wstring exe = d + L"\\GTA6Box.exe";
                if (!HttpDownload(kClientUrl, exe, g_hwnd)) {
                    PostMessageW(g_hwnd, WM_APP + 3, 0, 0);
                    return 0;
                }
                PostMessageW(g_hwnd, WM_APP + 4, 0, 0);
                return 0;
            }, nullptr, 0, nullptr);
        } else if (g_state == L"bound") {
            g_status = L"这个激活码已绑定其它电脑，不能在这台使用";
            EnableWindow(g_btn, TRUE);
            InvalidateRect(h, nullptr, FALSE);
        } else if (g_state == L"disabled") {
            g_status = L"这个激活码已停用，请联系管理员";
            EnableWindow(g_btn, TRUE);
            InvalidateRect(h, nullptr, FALSE);
        } else {
            g_status = L"激活码不正确，检查一下再试";
            EnableWindow(g_btn, TRUE);
            InvalidateRect(h, nullptr, FALSE);
        }
        return 0;
    }
    case WM_APP + 3:
        g_status = L"下载失败，检查网络后重试";
        EnableWindow(g_btn, TRUE);
        g_downloading = false;
        g_pct = -1;
        InvalidateRect(h, nullptr, FALSE);
        return 0;
    case WM_APP + 4: {
        wchar_t dir[MAX_PATH]{};
        SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA, nullptr, 0, dir);
        std::wstring exe = std::wstring(dir) + L"\\GTA6Box\\setup\\GTA6Box.exe";
        g_status = L"下载完成，正在启动…";
        InvalidateRect(h, nullptr, FALSE);
        std::wstring args = L"--code " + g_code;
        ShellExecuteW(nullptr, L"open", exe.c_str(), args.c_str(), nullptr, SW_SHOWNORMAL);
        DestroyWindow(h);
        return 0;
    }
    case WM_COMMAND: {
        if (LOWORD(w) == 2) {
            wchar_t buf[64]{};
            GetWindowTextW(g_edit, buf, 63);
            g_code = buf;
            for (auto& ch : g_code) ch = towupper(ch);
            if (g_code.size() < 8) {
                g_status = L"激活码不完整，检查一下";
                InvalidateRect(h, nullptr, FALSE);
                return 0;
            }
            g_status = L"正在校验激活码…";
            EnableWindow(g_btn, FALSE);
            InvalidateRect(h, nullptr, FALSE);
            std::wstring code = g_code, fp = g_fp;
            CreateThread(nullptr, 0, [](LPVOID param) -> DWORD {
                auto* pair = reinterpret_cast<std::pair<std::wstring, std::wstring>*>(param);
                std::string body = "{\"code\":\"" + JsonEscape(ToUtf8(pair->first)) +
                                   "\",\"fingerprint\":\"" + JsonEscape(ToUtf8(pair->second)) + "\"}";
                std::string resp;
                auto* out = new std::wstring();
                if (HttpPost(g_apiBase + L"/api/check-code", body, resp))
                    *out = JsonStr(resp, "state");
                else
                    *out = L"error";
                delete pair;
                PostMessageW(g_hwnd, WM_APP + 2, (WPARAM)out, 0);
                return 0;
            }, new std::pair<std::wstring, std::wstring>(code, fp), 0, nullptr);
            return 0;
        }
        return 0;
    }
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, PWSTR cmd, int) {
    g_inst = inst;
    if (cmd && wcsstr(cmd, L"--api ")) {
        const wchar_t* q = wcsstr(cmd, L"--api ");
        if (q) { std::wstring s(q + 6); auto sp = s.find(L' '); if (sp != std::wstring::npos) s = s.substr(0, sp); g_apiBase = s; }
    }
    if (cmd && wcsstr(cmd, L"--selftest")) {
        DetectHardware();
        FILE* f = nullptr;
        _wfopen_s(&f, L"probe-selftest.txt", L"w, ccs=UTF-8");
        if (f) {
            fwprintf(f, L"gpu=%ls\nvendor=%ls\ncpu=%ls\nram_mb=%d\nos=%ls\nfp=%ls\n",
                     g_gpu.c_str(), g_vendor.c_str(), g_cpu.c_str(), g_ramMb, g_os.c_str(), g_fp.c_str());
            fclose(f);
        }
        ExitProcess(0);
    }
    GdiplusStartupInput gi;
    ULONG_PTR token = 0;
    GdiplusStartup(&token, &gi, nullptr);
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    DetectHardware();
    LoadBackground();
    ReportProbe();

    WNDCLASSW wc{}; wc.lpfnWndProc = WndProc; wc.hInstance = inst;
    wc.lpszClassName = L"GTA6BoxSetup"; wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(inst, L"APPICON");
    wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
    RegisterClassW(&wc);
    RECT r{ 0, 0, 620, 320 };
    AdjustWindowRect(&r, WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU, FALSE);
    HWND h = CreateWindowExW(0, L"GTA6BoxSetup", L"GTA6Box 安装程序",
                             WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
                             CW_USEDEFAULT, CW_USEDEFAULT, r.right - r.left, r.bottom - r.top,
                             nullptr, nullptr, inst, nullptr);
    g_hwnd = h;
    ShowWindow(h, SW_SHOW); UpdateWindow(h);
    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0)) { TranslateMessage(&msg); DispatchMessageW(&msg); }
    GdiplusShutdown(token);
    return 0;
}
