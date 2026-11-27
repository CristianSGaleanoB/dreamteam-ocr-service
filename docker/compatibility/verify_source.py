"""Verify that a frozen runtime helper preserves the documented source's executable AST.

Raw-byte identity remains authoritative for the versioned runtime artifact. Only
recognized module, class and function docstrings are removed for the additional
source-equivalence check; expressions, literals and type comments remain compared.
"""
import argparse
import ast
import hashlib
import json
from pathlib import Path

MANIFEST_SHA256 = "e45d77e84c09faf22fea6d79533451a375922ea1ddb3833f989ec963ecfb320e"


class WithoutDocstrings(ast.NodeTransformer):
    def visit(self, node):
        node = super().visit(node)
        if isinstance(node, (ast.Module, ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            if ast.get_docstring(node, clean=False) is not None:
                node.body = node.body[1:]
        return node


def executable_ast(content):
    tree = ast.parse(content, type_comments=True)
    return ast.dump(WithoutDocstrings().visit(tree), include_attributes=False)


def verify(source, artifact, manifest):
    manifest_bytes = manifest.read_bytes()
    if hashlib.sha256(manifest_bytes).hexdigest() != MANIFEST_SHA256:
        raise ValueError("Frozen v4 manifest identity mismatch")
    preparation = json.loads(manifest_bytes)["input_preparation"]
    if preparation["script_path"] != "/app/Engines/prepare_image.py":
        raise ValueError("Unexpected frozen helper path")
    frozen = artifact.read_bytes()
    if hashlib.sha256(frozen).hexdigest() != preparation["script_sha256"]:
        raise ValueError("Frozen helper byte identity mismatch")
    if executable_ast(source.read_bytes()) != executable_ast(frozen):
        raise ValueError("Documented source differs functionally; review a new compatibility identity")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--artifact", type=Path, required=True)
    parser.add_argument("--manifest", type=Path, required=True)
    args = parser.parse_args()
    verify(args.source, args.artifact, args.manifest)
    print("PASS: exact v4 artifact identity and documented-source executable equivalence")


if __name__ == "__main__":
    main()
