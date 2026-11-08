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
            if child.name in EXCLUDED or child.name.startswith(".env."):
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
    args = parser.parse_args()
    workspace = Path(__file__).resolve().parents[2]
    output = args.output.resolve()
    if output == workspace or workspace in output.parents:
        parser.error("Use a new output directory outside the workspace.")
    output.mkdir(mode=0o700, parents=True, exist_ok=False)
    inputs = {
        "paperless-ngx": [
            "Dockerfile",
            "pyproject.toml",
            "uv.lock",
            "src",
            "src-ui",
            "docker/rootfs",
            "PaperlessAcl/Dockerfile",
            "PaperlessAcl/src",
            "specs/ocr-migration-design/contracts",
        ],
        "ocr-service": [
            "Dockerfile",
            "global.json",
            "Directory.Build.props",
            "Directory.Packages.props",
            "src",
            "contracts",
            "tools/OcrService.Database.Migrate",
        ],
    }
    for component, paths in inputs.items():
        for relative in paths:
            copy_source(workspace / component / relative, output / component / relative)
    print(
        "Prepared isolated source-only build contexts; no runtime environment was generated."
    )


if __name__ == "__main__":
    main()
