#pragma once
// bmbridge: thin flat-C wrapper over the DeckLink IP (SMPTE 2110) API, for use from C# via P/Invoke.
#include <stdint.h>

#ifdef BMBRIDGE_EXPORTS
#define BM_API extern "C" __declspec(dllexport)
#else
#define BM_API extern "C" __declspec(dllimport)
#endif

// Return codes (0 = success, negative = error)
enum BmResult {
    BM_OK          =  0,
    BM_E_FAIL      = -1,  // SDK call failed
    BM_E_NO_DEVICE = -2,  // driver missing or device index not found
    BM_E_NO_IP     = -3,  // device has no IP (ST 2110) extensions
    BM_E_NO_FLOW   = -4,  // flow id not found
    BM_E_BUFFER    = -5,  // output buffer too small (see *needed)
    BM_E_MISMATCH  = -6,  // SDP written but read-back differs (card may have rejected it)
    BM_E_ARG       = -7   // bad argument
};

#pragma pack(push, 8)
struct BmFlowInfo {
    int64_t id;            // flow id (BMDIPFlowID)
    int32_t rawType;       // raw bmdDeckLinkIPFlowType value (video/audio/ancillary)
    int32_t rawDirection;  // raw bmdDeckLinkIPFlowDirection value (input/output)
};
#pragma pack(pop)

#pragma pack(push, 8)
struct BmDeviceInfo {
    int32_t index;            // pass this to bm_open()
    int32_t hasIpExtensions;  // 1 if the device supports SMPTE 2110 IP flows
    char    name[128];        // display name, UTF-8, null-terminated
};
#pragma pack(pop)

typedef void* BmDeviceHandle;

BM_API int  bm_init();
BM_API void bm_shutdown();

// Enumerates all DeckLink devices (call bm_init first). No bm_open needed.
// Fills 'out' with up to 'max' entries; *count receives the number written (0 = none found).
BM_API int  bm_list_devices(BmDeviceInfo* out, int max, int* count);

BM_API int  bm_open(int deviceIndex, BmDeviceHandle* outHandle);
BM_API void bm_close(BmDeviceHandle h);
BM_API int  bm_device_name(BmDeviceHandle h, char* buf, int bufLen, int* needed);

// Fills 'out' with up to 'max' flows; *count receives the number written.
BM_API int  bm_list_flows(BmDeviceHandle h, BmFlowInfo* out, int max, int* count);

// Output (sender) flow: reads the SDP the card offers.
BM_API int  bm_get_sender_sdp(BmDeviceHandle h, int64_t flowId, char* buf, int bufLen, int* needed);

// Input (receiver) flow: writes the peer SDP, then reads it back to verify.
BM_API int  bm_set_receiver_sdp(BmDeviceHandle h, int64_t flowId, const char* sdpUtf8);

// Input (receiver) flow: reads the currently configured peer SDP.
BM_API int  bm_get_receiver_sdp(BmDeviceHandle h, int64_t flowId, char* buf, int bufLen, int* needed);

// Output (sender) flow: sets the destination address ("<ip>:<port>") on the
// ETH connector identified by 'connector' and persists it to preferences.
// The config item (video/audio/ancillary) is chosen from the flow's type.
BM_API int  bm_set_flow_output_address(BmDeviceHandle h, int64_t flowId, uint64_t connector, const char* addressUtf8);

// Output (sender) flow: reads the currently configured destination address.
BM_API int  bm_get_flow_output_address(BmDeviceHandle h, int64_t flowId, uint64_t connector, char* buf, int bufLen, int* needed);

BM_API int  bm_enable_flow(BmDeviceHandle h, int64_t flowId, int enable);
