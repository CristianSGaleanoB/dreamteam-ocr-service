import ipaddress
import json
import unittest
from unittest.mock import patch

from test_cloud_onboarding import CloudPreparationFixture
import network_configuration


class NetworkOnboardingTests(CloudPreparationFixture, unittest.TestCase):
    def test_allocation_excludes_existing_docker_and_host_networks(self):
        occupied = [ipaddress.ip_network(value) for value in ["10.0.0.0/8", "172.16.0.0/16", "172.17.0.0/16", "192.168.0.0/24"]]
        selected = [ipaddress.ip_network(value) for value in network_configuration.choose_subnets(occupied, 7)]
        self.assertEqual(len(selected), 7)
        for index, subnet in enumerate(selected):
            self.assertEqual(subnet.prefixlen, 28)
            self.assertFalse(any(subnet.overlaps(used) for used in occupied + selected[:index]))

    def test_exhausted_private_ranges_fail_without_selecting_public_addresses(self):
        with self.assertRaisesRegex(RuntimeError, "No nonoverlapping"):
            network_configuration.choose_subnets([ipaddress.ip_network(value) for value in ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"]], 1)

    def test_network_plan_is_private_persistent_and_keeps_existing_networks(self):
        existing = dict(Name=self.dev.PROJECT + "_iam", Labels={"com.sd6.state": str(self.state)},
            IPAM=dict(Config=[dict(Subnet="172.22.0.0/16")]))
        def docker(*args, **kwargs):
            return b"network-id" if "ls" in args else json.dumps([existing, dict(Name="foreign", IPAM=dict(Config=None))]).encode()
        with patch.object(self.dev, "docker", side_effect=docker), patch.object(network_configuration, "host_routes", return_value=[]):
            network_configuration.ensure(self.dev)
            path = self.state / "network-plan.json"
            before = path.read_bytes()
            network_configuration.ensure(self.dev)
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)
            self.assertEqual(str(network_configuration.load_plan(self.dev)["iam"]), "172.22.0.0/16")
        self.assertIn(str(path), self.dev.compose_without_azure("config"))


if __name__ == "__main__":
    unittest.main()
