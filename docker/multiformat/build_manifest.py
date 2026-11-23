"""Measure the deployment image during build; never reuse qualification assembly pins."""
import argparse
import hashlib
import json
from pathlib import Path

BASE_PIN = 'e45d77e84c09faf22fea6d79533451a375922ea1ddb3833f989ec963ecfb320e'


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def write_manifest(app):
    deployment = app / 'deployment'
    contracts = app / 'contracts'
    baseline = deployment / 'engine-manifest-image.compatibility-v4.json'
    if digest(baseline) != BASE_PIN:
        raise ValueError('Existing v4 base manifest changed; review a new base identity separately')
    base = json.loads(baseline.read_text())
    measured = list(base['tool_files'].values()) + [
        {'path': base['language_data_path'], 'sha256': base['language_data_digest']},
        {'path': base['input_preparation']['script_path'], 'sha256': base['input_preparation']['script_sha256']},
        {'path': base['input_preparation']['executable_path'], 'sha256': base['input_preparation']['executable_sha256']},
    ]
    for item in measured:
        if digest(item['path']) != item['sha256']:
            raise ValueError('Built runtime does not match existing base manifest: ' + item['path'])
    manifest = {
        'revision': 'multiformat/1',
        'base_engine_manifest_sha256': BASE_PIN,
        'contract_manifest_sha256': digest(contracts / 'manifest.sha256'),
        'assemblies': {name: digest(app / (name + '.dll')) for name in (
            'OcrService.Infrastructure', 'OcrService.Application', 'PaperlessAcl.Contracts')},
        'dependency_locks': {name: digest(contracts / name) for name in (
            'engine-requirements.txt', 'multiformat-requirements.txt')},
        'scripts': {key: {'path': str(app / 'Engines' / name), 'sha256': digest(app / 'Engines' / name)}
                    for key, name in [('preparation', 'prepare_multiformat.py'), ('extraction', 'process_multiformat.py')]},
        'auxiliaries': json.loads((deployment / 'auxiliaries.json').read_text()),
    }
    target = deployment / 'multiformat-manifest.json'
    target.write_text(json.dumps(manifest, sort_keys=True, indent=2) + '\n')
    (deployment / 'deployment-pins.env').write_text('SD6_MULTIFORMAT_MANIFEST_SHA256=' + digest(target) + '\n')
    return manifest


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, default=Path('/app'))
    write_manifest(parser.parse_args().app)
