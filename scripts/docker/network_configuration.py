import ipaddress
import json
import socket
from pathlib import Path

from cloud_onboarding import atomic_write, preparation_lock, validate_private

NETWORKS = {
    "iam", "iam-database", "g5", "ocr-database", "conversion",
    "tika-conversion", "gotenberg-conversion",
}


def choose_subnets(occupied, count):
    available = [ipaddress.ip_network(value) for value in ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"]]
    for used in occupied:
        if used.version != 4:
            continue
        remaining = []
        for candidate in available:
            if not candidate.overlaps(used):
                remaining.append(candidate)
            elif not candidate.subnet_of(used):
                remaining.extend(candidate.address_exclude(used))
        available = remaining
    result = []
    for candidate in sorted(available, key=lambda network: int(network.network_address)):
        if candidate.prefixlen > 28:
            continue
        for subnet in candidate.subnets(new_prefix=28):
            result.append(str(subnet))
            if len(result) == count:
                return result
    raise RuntimeError("No nonoverlapping private IPv4 subnets available; existing networks preserved")


def host_routes():
    result = []
    for row in Path("/proc/net/route").read_text().splitlines()[1:]:
        fields = row.split()
        if int(fields[7], 16):
            address = socket.inet_ntoa(bytes.fromhex(fields[1])[::-1])
            mask = socket.inet_ntoa(bytes.fromhex(fields[7])[::-1])
            result.append(ipaddress.ip_network(address + "/" + mask, strict=False))
    return result


def load_plan(dev):
    path = dev.STATE / "network-plan.json"
    validate_private(dev, path)
    value = json.loads(path.read_text())
    if set(value) != {"networks"} or set(value["networks"]) != NETWORKS:
        raise RuntimeError("Invalid Docker network plan; retained state requires review")
    subnets = {}
    for name, definition in value["networks"].items():
        if set(definition) != {"ipam"} or set(definition["ipam"]) != {"config"}:
            raise RuntimeError("Invalid Docker network plan")
        config = definition["ipam"]["config"]
        if len(config) != 1 or set(config[0]) != {"subnet"}:
            raise RuntimeError("Invalid Docker subnet configuration")
        subnet = ipaddress.ip_network(config[0]["subnet"])
        if subnet.version != 4 or not subnet.is_private or any(subnet.overlaps(other) for other in subnets.values()):
            raise RuntimeError("Invalid or overlapping Docker subnets")
        subnets[name] = subnet
    return subnets


def ensure(dev):
    with preparation_lock(dev):
        path = dev.STATE / "network-plan.json"
        identifiers = dev.docker("docker", "network", "ls", "-q").decode().split()
        records = json.loads(dev.docker("docker", "network", "inspect", *identifiers)) if identifiers else []
        occupied = host_routes()
        existing = {}
        for record in records:
            ranges = [ipaddress.ip_network(value["Subnet"]) for value in (record.get("IPAM", {}).get("Config") or []) if value.get("Subnet")]
            owned = record.get("Labels") or {}
            name = record["Name"].removeprefix(getattr(dev, "RESOURCE_PROJECT", dev.PROJECT) + "_")
            if record["Name"].startswith(getattr(dev, "RESOURCE_PROJECT", dev.PROJECT) + "_") and name in NETWORKS:
                if owned.get("com.sd6.state") != str(dev.STATE) or len(ranges) != 1 or ranges[0].version != 4:
                    raise RuntimeError("Existing development network ownership/addressing requires review")
                existing[name] = ranges[0]
            else:
                occupied.extend(ranges)
        if path.exists() or path.is_symlink():
            selected = load_plan(dev)
            if any(selected[name] != subnet for name, subnet in existing.items()) or any(
                    subnet.overlaps(used) for name, subnet in selected.items() if name not in existing for used in occupied if used.version == 4):
                raise RuntimeError("Retained network plan conflicts with host/Docker addressing; no network changed")
            return
        if set(existing) == NETWORKS:
            return
        missing = sorted(NETWORKS - existing.keys())
        selected = choose_subnets([*occupied, *existing.values()], len(missing))
        subnets = dict(existing, **dict(zip(missing, selected, strict=True)))
        atomic_write(path, json.dumps({"networks": {name: {"ipam": {"config": [{"subnet": str(subnet)}]}} for name, subnet in subnets.items()}}, indent=2) + "\n")
        load_plan(dev)
    print("Persisted nonoverlapping development network plan; no existing network changed.")
