import argparse
import shutil
from pathlib import Path

EXCLUDED = {
    ".git",
    ".gitignore",
    ".env",
    ".venv",
    "node_modules",
    "bin",
    "obj",
    "__pycache__",
    ".pytest_cache",
    ".mypy_cache",
    ".ruff_cache",
    "test-results",
}


def copy_source(source, target):
    if source.is_symlink():
        raise ValueError(
            "Build input contains a symbolic link; review it before packaging."
        )
    if source.is_dir():
        target.mkdir(parents=True)
        for child in sorted(source.iterdir()):
            runtime_bin = child.name == "bin" and "rootfs" in child.parts
            if (child.name in EXCLUDED and not runtime_bin) or child.name.startswith(
                ".env."
            ):
                continue
            copy_source(child, target / child.name)
        shutil.copystat(source, target)
    elif source.is_file():
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
    else:
        raise ValueError("Build input is not an ordinary file or directory.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--paperless-repository", type=Path)
    parser.add_argument("--ocr-repository", type=Path)
    args = parser.parse_args()
    workspace = Path(__file__).resolve().parents[2]
    repositories = {
        "paperless-ngx": (
            args.paperless_repository or workspace / "paperless-ngx"
        ).resolve(),
        "ocr-service": (args.ocr_repository or workspace / "ocr-service").resolve(),
    }
    output = args.output.resolve()
    if any(output == repo or repo in output.parents for repo in repositories.values()):
        parser.error("Use a new output directory outside the workspace.")
    output.mkdir(mode=0o700, parents=True, exist_ok=False)
    inputs = {
        "paperless-ngx": [
            "Dockerfile",
            ".dockerignore",
            "pyproject.toml",
            "uv.lock",
            "src",
            "src-ui",
            "docker/rootfs",
            "PaperlessAcl/Dockerfile",
            "PaperlessAcl/Dockerfile.dockerignore",
            "PaperlessAcl/src",
            "contracts/ocr",
        ],
        "ocr-service": [
            "Dockerfile",
            "Dockerfile.dockerignore",
            "global.json",
            "Directory.Build.props",
            "Directory.Packages.props",
            "src",
            "contracts",
            "docker/azure",
            "docker/compatibility",
            "docker/multiformat",
            "docker/manifests/engine-manifest-image.compatibility-v4.json",
            "tools/OcrService.Database.Migrate",
        ],
    }
    for component, paths in inputs.items():
        for relative in paths:
            copy_source(
                repositories[component] / relative, output / component / relative
            )
    print(
        "Prepared isolated source-only build contexts; no runtime environment was generated."
    )


if __name__ == "__main__":
    main()
