
#define COBJMACROS
#include <stdbool.h>
#include <stdio.h>
#include "soullink_d3d11_topology.h"

static bool report_adapter(ID3D11Device* device, sl_adapter_kind kind,
                           const DXGI_ADAPTER_DESC1* description, void* context)
{
	(void)device;
	(void)description;
	unsigned* available = context;
	*available |= kind == SL_ADAPTER_INTEGRATED ? 1u : 2u;
	return *available == 3u;
}

int main(void)
{
	sl_adapter_topology_state topology = { 0 };
	sl_open_adapter_topology(&topology);
	unsigned available = 0;
	bool matching_adapter_found = false;
	sl_visit_h264_adapters(&topology, SL_ADAPTER_UNKNOWN, report_adapter, &available, &matching_adapter_found);
	sl_close_adapter_topology(&topology);
	printf("SOULLINK_RDP_ADAPTERS=%u\n", available);
	return 0;
}
