import copy
import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts/docker"))
from iam_configuration import GRANTS, REALM, IamConfigurationError, upgrade


class FixtureApi:
    def __init__(self):
        self.scopes = {}
        self.clients = {
            name: {
                "id": name,
                "clientId": name,
                "secret": "synthetic-preserved",
                "optional": ["unrelated"],
            }
            for name in [*GRANTS, "ocr-svc6-operator"]
        }
        self.users = [{"id": "preserved-user"}]
        self.writes = []

    def request(self, method, path, body=None):
        if method != "GET":
            self.writes.append((method, path))
        if path == REALM + "/client-scopes":
            if method == "POST":
                self.scopes[body["name"]] = {**copy.deepcopy(body), "id": body["name"]}
                return None
            return list(self.scopes.values())
        if "/clients?clientId=" in path:
            return [self.clients[path.split("=")[1]]]
        if "/client-scopes/" in path:
            name = path.split("/client-scopes/")[1].split("/")[0]
            if method == "GET":
                return self.scopes[name]
            self.scopes[name].setdefault("protocolMappers", []).append(body)
            return None
        if method == "PUT" and "/optional-client-scopes/" in path:
            client, scope = path.split("/clients/")[1].split("/optional-client-scopes/")
            if scope not in self.clients[client]["optional"]:
                self.clients[client]["optional"].append(scope)
            return None
        raise AssertionError((method, path))


class IamUpgradeTests(unittest.TestCase):
    def setUp(self):
        self.realm = json.loads(
            (
                Path(__file__).resolve().parents[2] / "docker/keycloak/ocr-realm.json"
            ).read_text()
        )
        self.api = FixtureApi()

    def test_additive_upgrade_is_idempotent_and_preserves_unrelated_data(self):
        users = copy.deepcopy(self.api.users)
        upgrade(self.api, self.realm)
        once = copy.deepcopy(self.api.clients)
        upgrade(self.api, self.realm)
        self.assertEqual(once, self.api.clients)
        self.assertEqual(users, self.api.users)
        self.assertEqual(
            ["unrelated"], self.api.clients["ocr-svc6-operator"]["optional"]
        )
        for client, scope in GRANTS.items():
            self.assertEqual(["unrelated", scope], self.api.clients[client]["optional"])
            self.assertEqual("synthetic-preserved", self.api.clients[client]["secret"])
        self.assertFalse(any(method == "DELETE" for method, _ in self.api.writes))

    def test_conflicting_scope_is_preserved_and_rejected(self):
        self.api.scopes["ocr.config.manage"] = {
            "id": "ocr.config.manage",
            "name": "ocr.config.manage",
            "protocol": "saml",
        }
        with self.assertRaises(IamConfigurationError):
            upgrade(self.api, self.realm)
        self.assertEqual("saml", self.api.scopes["ocr.config.manage"]["protocol"])

    def test_partial_upgrade_resumes_missing_audience_mapper(self):
        upgrade(self.api, self.realm)
        self.api.scopes["ocr.config.manage"]["protocolMappers"] = []
        upgrade(self.api, self.realm)
        self.assertEqual(
            1, len(self.api.scopes["ocr.config.manage"]["protocolMappers"])
        )

    def test_conflicting_mapper_is_never_overwritten(self):
        upgrade(self.api, self.realm)
        self.api.scopes["ocr.config.manage"]["protocolMappers"][0]["config"][
            "included.custom.audience"
        ] = "wrong"
        with self.assertRaises(IamConfigurationError):
            upgrade(self.api, self.realm)

    def test_fresh_realm_assigns_only_the_two_narrow_scopes(self):
        for client in self.realm["clients"]:
            scopes = set(client["optionalClientScopes"])
            self.assertEqual(
                scopes & set(GRANTS.values()),
                {GRANTS[client["clientId"]]} if client["clientId"] in GRANTS else set(),
            )
