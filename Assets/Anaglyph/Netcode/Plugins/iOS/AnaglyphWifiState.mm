#import <Foundation/Foundation.h>
#import <arpa/inet.h>
#import <ifaddrs.h>
#import <net/if.h>
#import <string.h>

// Wi-Fi and wired adapters use en interfaces. Cellular and peer-to-peer links have other names.
extern "C" uint32_t AnaglyphLocalIPv4()
{
	struct ifaddrs *interfaces = NULL;
	if (getifaddrs(&interfaces) != 0) return 0;

	uint32_t address = 0;
	for (struct ifaddrs *item = interfaces; item != NULL; item = item->ifa_next)
	{
		if (item->ifa_addr == NULL || item->ifa_addr->sa_family != AF_INET) continue;
		if (!(item->ifa_flags & IFF_UP) || !(item->ifa_flags & IFF_RUNNING)) continue;
		if (strncmp(item->ifa_name, "en", 2) != 0) continue;
		uint32_t ip = ntohl(((struct sockaddr_in *)item->ifa_addr)->sin_addr.s_addr);
		if (ip == 0 || (ip >> 24) == 127 || (ip >> 16) == 0xA9FE) continue;
		address = ip;
		if (strcmp(item->ifa_name, "en0") == 0) break;
	}
	freeifaddrs(interfaces);
	return address;
}

// iOS has no public call for the Wi-Fi switch. The peer-to-peer Wi-Fi interface awdl0 is up exactly while Wi-Fi is on.
static const char *const PeerToPeerWifiInterfaceName = "awdl0";

extern "C" int AnaglyphIsWifiEnabled()
{
    struct ifaddrs *interfaces = NULL;
    if (getifaddrs(&interfaces) != 0) return 1;

    BOOL up = NO;
    for (struct ifaddrs *interface = interfaces; interface != NULL && !up; interface = interface->ifa_next)
        up = strcmp(interface->ifa_name, PeerToPeerWifiInterfaceName) == 0 && (interface->ifa_flags & IFF_UP);
    freeifaddrs(interfaces);
    return up;
}
