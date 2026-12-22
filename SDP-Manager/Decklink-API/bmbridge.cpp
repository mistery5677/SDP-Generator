// bmbridge.cpp - Windows. Build as a x64 DLL with BMBRIDGE_EXPORTS defined.
//
// Prerequisites:
//  * Desktop Video SDK: compile DeckLinkAPI.idl with midl to get DeckLinkAPI_h.h and DeckLinkAPI_i.c,
//    and add both to the project.
//  * Link: ole32.lib oleaut32.lib
//
// VERIFY against DeckLinkAPI.h of YOUR SDK version: the interface names below come from the SDK
// documentation, but check the exact enum identifiers (marked with "VERIFY").

#ifndef BMBRIDGE_EXPORTS
#define BMBRIDGE_EXPORTS
#endif

#include "bmbridge.h"
#include <windows.h>
#include <string>
#include "DeckLinkAPI_h.h"

struct BmDevice {
    IDeckLink*             dl = nullptr;
    IDeckLinkIPExtensions* ip = nullptr;
};

// ---------- helpers ----------
static std::wstring ToWide(const char* utf8) {
    if (!utf8) return L"";
    int n = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    std::wstring w(n > 0 ? n - 1 : 0, L'\0');
    if (n > 1) MultiByteToWideChar(CP_UTF8, 0, utf8, -1, &w[0], n);
    return w;
}

static std::string ToUtf8(BSTR b) {
    if (!b) return "";
    int n = WideCharToMultiByte(CP_UTF8, 0, b, -1, nullptr, 0, nullptr, nullptr);
    std::string s(n > 0 ? n - 1 : 0, '\0');
    if (n > 1) WideCharToMultiByte(CP_UTF8, 0, b, -1, &s[0], n, nullptr, nullptr);
    return s;
}

static int CopyOut(const std::string& s, char* buf, int bufLen, int* needed) {
    int need = (int)s.size() + 1;
    if (needed) *needed = need;
    if (!buf || bufLen < need) return BM_E_BUFFER;
    memcpy(buf, s.c_str(), need);
    return BM_OK;
}

static std::string StripCR(std::string s) {
    std::string r;
    for (char c : s) if (c != '\r') r.push_back(c);
    while (!r.empty() && (r.back() == '\n' || r.back() == ' ')) r.pop_back();
    return r;
}

// Returns the flow (caller must Release) or nullptr.
static IDeckLinkIPFlow* GetFlow(BmDevice* d, int64_t id) {
    IDeckLinkIPFlow* f = nullptr;
    if (d->ip->GetIPFlowByID((BMDIPFlowID)id, &f) != S_OK) return nullptr;
    return f;
}

// ---------- lifecycle ----------
BM_API int bm_init() {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    // S_FALSE = already initialised; RPC_E_CHANGED_MODE = caller already set STA (still usable)
    return (SUCCEEDED(hr) || hr == RPC_E_CHANGED_MODE) ? BM_OK : BM_E_FAIL;
}

BM_API void bm_shutdown() { CoUninitialize(); }

BM_API int bm_list_devices(BmDeviceInfo* out, int max, int* count) {
    if (!out || !count || max <= 0) return BM_E_ARG;
    *count = 0;

    IDeckLinkIterator* it = nullptr;
    if (CoCreateInstance(CLSID_CDeckLinkIterator, nullptr, CLSCTX_ALL,
                         IID_IDeckLinkIterator, (void**)&it) != S_OK)
        return BM_E_NO_DEVICE; // Desktop Video driver not installed

    IDeckLink* dl = nullptr;
    int index = 0; // same ordering as bm_open()
    while (it->Next(&dl) == S_OK) {
        if (*count < max) {
            BmDeviceInfo& info = out[*count];
            memset(&info, 0, sizeof(info));
            info.index = index;

            BSTR name = nullptr;
            if (dl->GetDisplayName(&name) == S_OK) {
                std::string s = ToUtf8(name);
                SysFreeString(name);
                strncpy_s(info.name, sizeof(info.name), s.c_str(), _TRUNCATE);
            }

            IDeckLinkIPExtensions* ip = nullptr;
            if (dl->QueryInterface(IID_IDeckLinkIPExtensions, (void**)&ip) == S_OK) {
                info.hasIpExtensions = 1;
                ip->Release();
            }
            (*count)++;
        }
        index++;
        dl->Release();
        dl = nullptr;
    }
    it->Release();
    return BM_OK;
}

BM_API int bm_open(int deviceIndex, BmDeviceHandle* outHandle) {
    if (!outHandle || deviceIndex < 0) return BM_E_ARG;
    *outHandle = nullptr;

    IDeckLinkIterator* it = nullptr;
    if (CoCreateInstance(CLSID_CDeckLinkIterator, nullptr, CLSCTX_ALL,
                         IID_IDeckLinkIterator, (void**)&it) != S_OK)
        return BM_E_NO_DEVICE; // Desktop Video driver not installed

    IDeckLink* dl = nullptr;
    int i = 0;
    while (it->Next(&dl) == S_OK) {
        if (i++ == deviceIndex) break;
        dl->Release();
        dl = nullptr;
    }
    it->Release();
    if (!dl) return BM_E_NO_DEVICE;

    IDeckLinkIPExtensions* ip = nullptr;
    if (dl->QueryInterface(IID_IDeckLinkIPExtensions, (void**)&ip) != S_OK) {
        dl->Release();
        return BM_E_NO_IP;
    }

    BmDevice* d = new BmDevice();
    d->dl = dl;
    d->ip = ip;
    *outHandle = d;
    return BM_OK;
}

BM_API void bm_close(BmDeviceHandle h) {
    BmDevice* d = (BmDevice*)h;
    if (!d) return;
    if (d->ip) d->ip->Release();
    if (d->dl) d->dl->Release();
    delete d;
}

BM_API int bm_device_name(BmDeviceHandle h, char* buf, int bufLen, int* needed) {
    BmDevice* d = (BmDevice*)h;
    if (!d) return BM_E_ARG;
    BSTR name = nullptr;
    if (d->dl->GetDisplayName(&name) != S_OK) return BM_E_FAIL;
    std::string s = ToUtf8(name);
    SysFreeString(name);
    return CopyOut(s, buf, bufLen, needed);
}

// ---------- flows ----------
BM_API int bm_list_flows(BmDeviceHandle h, BmFlowInfo* out, int max, int* count) {
    BmDevice* d = (BmDevice*)h;
    if (!d || !out || !count) return BM_E_ARG;
    *count = 0;

    IDeckLinkIPFlowIterator* it = nullptr;
    if (d->ip->GetDeckLinkIPFlowIterator(&it) != S_OK) return BM_E_FAIL;

    IDeckLinkIPFlow* f = nullptr;
    while (*count < max && it->Next(&f) == S_OK) {
        IDeckLinkIPFlowAttributes* a = nullptr;
        if (f->QueryInterface(IID_IDeckLinkIPFlowAttributes, (void**)&a) == S_OK) {
            int64_t id = 0, type = 0, dir = 0;
            a->GetInt(bmdDeckLinkIPFlowID,        &id);   // VERIFY identifier
            a->GetInt(bmdDeckLinkIPFlowType,      &type); // named in the SDK docs
            a->GetInt(bmdDeckLinkIPFlowDirection, &dir);  // VERIFY identifier
            out[*count].id           = id;
            out[*count].rawType      = (int32_t)type;
            out[*count].rawDirection = (int32_t)dir;
            (*count)++;
            a->Release();
        }
        f->Release();
        f = nullptr;
    }
    it->Release();
    return BM_OK;
}

BM_API int bm_get_sender_sdp(BmDeviceHandle h, int64_t flowId, char* buf, int bufLen, int* needed) {
    BmDevice* d = (BmDevice*)h;
    if (!d) return BM_E_ARG;
    IDeckLinkIPFlow* f = GetFlow(d, flowId);
    if (!f) return BM_E_NO_FLOW;

    int rc = BM_E_FAIL;
    IDeckLinkIPFlowStatus* st = nullptr;
    if (f->QueryInterface(IID_IDeckLinkIPFlowStatus, (void**)&st) == S_OK) {
        BSTR sdp = nullptr;
        if (st->GetString(bmdDeckLinkIPFlowSDP, &sdp) == S_OK) { // VERIFY identifier
            std::string s = ToUtf8(sdp);
            SysFreeString(sdp);
            rc = CopyOut(s, buf, bufLen, needed);
        }
        st->Release();
    }
    f->Release();
    return rc;
}

BM_API int bm_set_receiver_sdp(BmDeviceHandle h, int64_t flowId, const char* sdpUtf8) {
    BmDevice* d = (BmDevice*)h;
    if (!d || !sdpUtf8) return BM_E_ARG;
    IDeckLinkIPFlow* f = GetFlow(d, flowId);
    if (!f) return BM_E_NO_FLOW;

    int rc = BM_E_FAIL;
    IDeckLinkIPFlowSetting* set = nullptr;
    if (f->QueryInterface(IID_IDeckLinkIPFlowSetting, (void**)&set) == S_OK) {
        std::wstring w = ToWide(sdpUtf8);
        BSTR in = SysAllocString(w.c_str());
        HRESULT hr = set->SetString(bmdDeckLinkIPFlowPeerSDP, in); // VERIFY identifier
        SysFreeString(in);

        if (hr == S_OK) {
            // The card may report success but keep the old SDP: read it back and compare.
            BSTR back = nullptr;
            if (set->GetString(bmdDeckLinkIPFlowPeerSDP, &back) == S_OK) {
                bool same = StripCR(ToUtf8(back)) == StripCR(sdpUtf8);
                SysFreeString(back);
                rc = same ? BM_OK : BM_E_MISMATCH;
            }
        }
        set->Release();
    }
    f->Release();
    return rc;
}

BM_API int bm_enable_flow(BmDeviceHandle h, int64_t flowId, int enable) {
    BmDevice* d = (BmDevice*)h;
    if (!d) return BM_E_ARG;
    IDeckLinkIPFlow* f = GetFlow(d, flowId);
    if (!f) return BM_E_NO_FLOW;
    HRESULT hr = enable ? f->Enable() : f->Disable();
    f->Release();
    return hr == S_OK ? BM_OK : BM_E_FAIL;
}
