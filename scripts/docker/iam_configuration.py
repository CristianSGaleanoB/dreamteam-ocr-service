import argparse
import base64
import http.client
import json
import os
import socket
import ssl
import stat
from pathlib import Path
from urllib.parse import urlencode

REALM = "/admin/realms/ocr-svc6"
GRANTS = {
    "paperless-django-ocr": "ocr.config.manage",
    "ocr-svc6-acl": "ocr.policy.read",
}
# Search clients share the realm; each maps to its scope and audiences.
SEARCH_GRANTS = {
    "paperless-django-search": ("search.request", ["paperless-search-acl"]),
    "paperless-acl-search": ("search.query", ["search-service"]),
}
SEARCH_SECRETS = {
    "paperless-django-search": "KEYCLOAK_DJANGO_SEARCH_SECRET",
    "paperless-acl-search": "KEYCLOAK_ACL_SEARCH_SECRET",
}


class IamConfigurationError(RuntimeError):
    pass


class KeycloakConnection(http.client.HTTPSConnection):
    def __init__(self, port, ca_file):
        super().__init__(
            "keycloak",
            port,
            timeout=15,
            context=ssl.create_default_context(cafile=ca_file),
        )

    def connect(self):
        raw = socket.create_connection(("127.0.0.1", self.port), self.timeout)
        try:
            self.sock = self._context.wrap_socket(raw, server_hostname=self.host)
        except BaseException:
            raw.close()
            raise


class KeycloakApi:
    def __init__(self, port, ca_file, bearer=None):
        self.port, self.ca_file, self.bearer = port, ca_file, bearer

    def request(self, method, path, body=None, *, form=False):
        content = (
            urlencode(body) if form else json.dumps(body) if body is not None else None
        )
        headers = {
            "Content-Type": "application/x-www-form-urlencoded"
            if form
            else "application/json"
        }
        if self.bearer:
            headers["Authorization"] = "Bearer " + self.bearer
        connection = KeycloakConnection(self.port, self.ca_file)
        try:
            connection.request(method, path, content, headers)
            response = connection.getresponse()
            raw = response.read(262145)
            if not 200 <= response.status < 300 or len(raw) > 262144:
                raise IamConfigurationError(
                    "Keycloak configuration request rejected; response suppressed"
                )
            return json.loads(raw) if raw else None
        except (OSError, ValueError, http.client.HTTPException):
            raise IamConfigurationError(
                "Keycloak configuration unavailable; private output suppressed"
            ) from None
        finally:
            connection.close()


def upgrade(api, realm):
    wanted = {
        s["name"]: s for s in realm["clientScopes"] if s["name"] in GRANTS.values()
    }
    found = {s["name"]: s for s in api.request("GET", REALM + "/client-scopes")}
    clients = {}
    for client, scope in GRANTS.items():
        matches = api.request(
            "GET", REALM + "/clients?" + urlencode({"clientId": client})
        )
        if len(matches) != 1 or matches[0].get("clientId") != client:
            raise IamConfigurationError(
                "Required service client missing or ambiguous; existing clients preserved"
            )
        clients[client] = matches[0]["id"]
        if scope not in found:
            api.request("POST", REALM + "/client-scopes", wanted[scope])
            found = {s["name"]: s for s in api.request("GET", REALM + "/client-scopes")}
        current = api.request("GET", REALM + "/client-scopes/" + found[scope]["id"])
        if current.get("protocol") != "openid-connect" or any(
            current.get("attributes", {}).get(k) != v
            for k, v in wanted[scope]["attributes"].items()
        ):
            raise IamConfigurationError(
                "Existing configuration scope conflicts; review it without overwriting"
            )
        mappers = current.get("protocolMappers", [])
        for expected in wanted[scope]["protocolMappers"]:
            existing = [m for m in mappers if m.get("name") == expected["name"]]
            if not existing:
                api.request(
                    "POST",
                    REALM
                    + "/client-scopes/"
                    + current["id"]
                    + "/protocol-mappers/models",
                    expected,
                )
            elif len(existing) != 1 or any(
                existing[0].get(k) != v for k, v in expected.items()
            ):
                raise IamConfigurationError(
                    "Existing audience mapper conflicts; review it without overwriting"
                )
        api.request(
            "PUT",
            REALM
            + "/clients/"
            + clients[client]
            + "/optional-client-scopes/"
            + current["id"],
        )


def verify(dev):
    config = dev.example(dev.STATE / "compose.env")
    values = dev.example(dev.STATE / "iam.env")
    api = KeycloakApi(
        int(config.get("SD6_IAM_PORT", 19443)), str(dev.STATE / "inputs/public/ca.pem")
    )
    for client, scope in GRANTS.items():
        secret = values[
            "KEYCLOAK_DJANGO_CLIENT_SECRET"
            if client == "paperless-django-ocr"
            else "KEYCLOAK_ACL_CLIENT_SECRET"
        ]
        check_grant(api, client, secret, scope, ["ocr-service"]
                    + (["paperless-acl"] if client == "paperless-django-ocr" else []))
    search_secrets = {
        client: values.get(variable) for client, variable in SEARCH_SECRETS.items()
    }
    if all(search_secrets.values()):
        for client, (scope, audiences) in SEARCH_GRANTS.items():
            check_grant(api, client, search_secrets[client], scope, audiences)
    else:
        print(
            "NOTICE: Search IAM identities are absent from this state; "
            "regenerate state to enable unified Search."
        )


def check_grant(api, client, secret, scope, audiences):
    result = api.request(
        "POST",
        "/realms/ocr-svc6/protocol/openid-connect/token",
        {
            "grant_type": "client_credentials",
            "client_id": client,
            "client_secret": secret,
            "scope": scope,
        },
        form=True,
    )
    try:
        encoded = result["access_token"].split(".")[1]
        claims = json.loads(
            base64.urlsafe_b64decode(encoded + "=" * (-len(encoded) % 4))
        )
        audience = claims.get("aud", [])
        if isinstance(audience, str):
            audience = [audience]
        if (
            claims.get("azp") != client
            or scope not in claims.get("scope", "").split()
            or any(expected not in audience for expected in audiences)
        ):
            raise ValueError()
    except (KeyError, IndexError, ValueError, TypeError):
        raise IamConfigurationError(
            "Required IAM scope or audience missing; run the additive IAM upgrade"
        ) from None


def main():
    import deployment as dev
    from operation_lock import locked

    parser = argparse.ArgumentParser(
        description="Add only Azure administration scopes to an existing realm. Critical-review draft."
    )
    parser.add_argument("--admin-token-file", type=Path, required=True)
    args = parser.parse_args()
    info = args.admin_token_file.lstat()
    if (
        not stat.S_ISREG(info.st_mode)
        or info.st_uid != os.getuid()
        or info.st_mode & 0o077
        or info.st_size > 32768
    ):
        raise IamConfigurationError(
            "Administrator token must be in an owner-only ordinary file"
        )
    bearer = args.admin_token_file.read_text().strip()
    if not bearer or any(c.isspace() for c in bearer):
        raise IamConfigurationError("Invalid administrator token file")
    with locked(dev.STATE, dev.REPO):
        dev.check()
        config = dev.example(dev.STATE / "compose.env")
        api = KeycloakApi(
            int(config.get("SD6_IAM_PORT", 19443)),
            str(dev.STATE / "inputs/public/ca.pem"),
            bearer,
        )
        upgrade(
            api, json.loads((dev.REPO / "docker/keycloak/ocr-realm.json").read_text())
        )
        verify(dev)
    print(
        "PASS: Azure configuration scopes upgraded and service credentials verified; existing realm data preserved"
    )


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, ValueError, KeyError):
        raise SystemExit(
            "IAM upgrade failed; private details suppressed. Review scope conflicts or operator permissions."
        ) from None
