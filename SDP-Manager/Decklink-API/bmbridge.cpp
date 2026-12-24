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

// The card normalizes line endings and drops the trailing newline when it stores
// the peer SDP, so compare the content without CRs or trailing whitespace.
static std::string NormalizeSdp(std::string s) {
    std::string r;
    for (char c : s) {
        if (c == '\r') continue;
        r.push_back(c);
    }
    while (!r.empty() && (r.back() == '\n' || r.back() == ' ' || r.back() == '\t')) r.pop_back();
    return r;
}

static std::string Trim(const std::string& s) {
    size_t begin = 0, end = s.size();
    while (begin < end && (s[begin] == ' ' || s[begin] == '\t' || s[begin] == '\r' || s[begin] == '\n')) begin++;
    while (end > begin && (s[end - 1] == ' ' || s[end - 1] == '\t' || s[end - 1] == '\r' || s[end - 1] == '\n')) end--;
    return s.substr(begin, end - begin);
}

static bool GetFlowTypeAndDirection(IDeckLinkIPFlow* f, int64_t* type, int64_t* direction) {
    if (!f) return false;
    IDeckLinkIPFlowAttributes* a = nullptr;
    if (f->QueryInterface(IID_IDeckLinkIPFlowAttributes, (void**)&a) != S_OK) return false;

    int64_t t = -1, d = -1;
    bool ok = a->GetInt(bmdDeckLinkIPFlowType, &t) == S_OK &&
              a->GetInt(bmdDeckLinkIPFlowDirection, &d) == S_OK;
    a->Release();
    if (ok) {
        if (type) *type = t;
        if (direction) *direction = d;
    }
    return ok;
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
                bool same = NormalizeSdp(ToUtf8(back)) == NormalizeSdp(sdpUtf8);
                SysFreeString(back);
                rc = same ? BM_OK : BM_E_MISMATCH;
            }
        }
        set->Release();
    }
    f->Release();
    return rc;
}

BM_API int bm_get_receiver_sdp(BmDeviceHandle h, int64_t flowId, char* buf, int bufLen, int* needed) {
    BmDevice* d = (BmDevice*)h;
    if (!d) return BM_E_ARG;
    IDeckLinkIPFlow* f = GetFlow(d, flowId);
    if (!f) return BM_E_NO_FLOW;

    int rc = BM_E_FAIL;
    IDeckLinkIPFlowSetting* set = nullptr;
    if (f->QueryInterface(IID_IDeckLinkIPFlowSetting, (void**)&set) == S_OK) {
        BSTR val = nullptr;
        if (set->GetString(bmdDeckLinkIPFlowPeerSDP, &val) == S_OK) {
            std::string s = ToUtf8(val);
            SysFreeString(val);
            rc = CopyOut(s, buf, bufLen, needed);
        }
        set->Release();
    }
    f->Release();
    return rc;
}

static bool GetOutputAddressConfigId(IDeckLinkIPFlow* f, BMDDeckLinkConfigurationID* id) {
    int64_t type = -1, dir = -1;
    if (!GetFlowTypeAndDirection(f, &type, &dir)) return false;
    if (dir != (int64_t)bmdDeckLinkIPFlowDirectionOutput) return false;
    switch (type) {
    case bmdDeckLinkIPFlowTypeVideo:     *id = bmdDeckLinkConfigParamEthernetVideoOutputAddress; return true;
    case bmdDeckLinkIPFlowTypeAudio:     *id = bmdDeckLinkConfigParamEthernetAudioOutputAddress; return true;
    case bmdDeckLinkIPFlowTypeAncillary: *id = bmdDeckLinkConfigParamEthernetAncillaryOutputAddress; return true;
    default: return false;
    }
}

static HRESULT ApplyOutputAddress(IDeckLinkConfiguration* cfg, BMDDeckLinkConfigurationID cfgId,
                                  ULONGLONG connector, const std::string& value, std::string* readback) {
    std::wstring w = ToWide(value.c_str());
    BSTR in = SysAllocString(w.c_str());
    HRESULT hr = cfg->SetStringWithParam(cfgId, connector, in);
    SysFreeString(in);
    if (readback) readback->clear();
    if (SUCCEEDED(hr)) {
        BSTR back = nullptr;
        if (cfg->GetStringWithParam(cfgId, connector, &back) == S_OK) {
            *readback = Trim(ToUtf8(back));
            SysFreeString(back);
        } else {
            hr = E_FAIL;
        }
    }
    return hr;
}

BM_API int bm_set_flow_output_address(BmDeviceHandle h, int64_t flowId, uint64_t connector, const char* addressUtf8) {
    BmDevice* d = (BmDevice*)h;
    if (!d || !addressUtf8 || !*addressUtf8) return BM_E_ARG;
    IDeckLinkIPFlow* f = GetFlow(d, flowId);
    if (!f) return BM_E_NO_FLOW;

    BMDDeckLinkConfigurationID cfgId;
    if (!GetOutputAddressConfigId(f, &cfgId)) {
        f->Release();
        return BM_E_ARG; // not a known output/sender flow
    }

    int rc = BM_E_FAIL;
    IDeckLinkConfiguration* cfg = nullptr;
    if (d->dl->QueryInterface(IID_IDeckLinkConfiguration, (void**)&cfg) == S_OK) {
        const std::string target = Trim(std::string(addressUtf8));
        const ULONGLONG conn = (ULONGLONG)connector;

        // Remember the previous value so a failed update can be rolled back.
        std::string previous;
        {
            BSTR prev = nullptr;
            if (cfg->GetStringWithParam(cfgId, conn, &prev) == S_OK) {
                previous = Trim(ToUtf8(prev));
                SysFreeString(prev);
            }
        }

        std::string got;
        HRESULT hr = ApplyOutputAddress(cfg, cfgId, conn, target, &got);
        bool applied = SUCCEEDED(hr) && got == target;

        // Some driver versions accept SetStringWithParam (S_OK) but ignore it when
        // only the port changes while the IP stays the same. Force an IP change
        // with a temporary multicast address on the same port, then re-apply target.
        if (!applied && SUCCEEDED(hr)) {
            size_t colon = target.find(':');
            std::string portPart = colon == std::string::npos ? std::string() : target.substr(colon);
            std::string temporary = "239.255.255.254" + portPart;
            if (target.rfind(temporary, 0) == 0) temporary = "239.255.255.253" + portPart;

            std::string tmpReadback;
            HRESULT hrTmp = ApplyOutputAddress(cfg, cfgId, conn, temporary, &tmpReadback);
            if (SUCCEEDED(hrTmp) && tmpReadback == temporary) {
                hr = ApplyOutputAddress(cfg, cfgId, conn, target, &got);
                applied = SUCCEEDED(hr) && got == target;
            }

            // Do not leave the card on the temporary address if target failed.
            if (!applied && !previous.empty()) {
                std::string restoreReadback;
                ApplyOutputAddress(cfg, cfgId, conn, previous, &restoreReadback);
            }
        }

        if (applied) {
            // Configuration changes are reverted when the interface is released
            // unless they are written to preferences.
            if (cfg->WriteConfigurationToPreferences() == S_OK) rc = BM_OK;
        } else if (SUCCEEDED(hr)) {
            rc = BM_E_MISMATCH;
        }
        cfg->Release();
    }
    f->Release();
    return rc;
}

BM_API int bm_get_flow_output_address(BmDeviceHandle h, int64_t flowId, uint64_t connector, char* buf, int bufLen, int* needed) {
    BmDevice* d = (BmDevice*)h;
    if (!d) return BM_E_ARG;
    IDeckLinkIPFlow* f = GetFlow(d, flowId);
    if (!f) return BM_E_NO_FLOW;

    BMDDeckLinkConfigurationID cfgId;
    if (!GetOutputAddressConfigId(f, &cfgId)) {
        f->Release();
        return BM_E_ARG;
    }

    int rc = BM_E_FAIL;
    IDeckLinkConfiguration* cfg = nullptr;
    if (d->dl->QueryInterface(IID_IDeckLinkConfiguration, (void**)&cfg) == S_OK) {
        BSTR val = nullptr;
        if (cfg->GetStringWithParam(cfgId, (ULONGLONG)connector, &val) == S_OK) {
            std::string s = ToUtf8(val);
            SysFreeString(val);
            rc = CopyOut(s, buf, bufLen, needed);
        }
        cfg->Release();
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
