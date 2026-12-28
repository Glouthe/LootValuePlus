"""Merge changes to Gordin's LootValue source while preserving local edits."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
BASELINE = ROOT / 'UpstreamBaseline'
UPSTREAM = 'https://github.com/Gordin/GameHelper2.git'


def normalized_files(folder):
    files = {}
    for directory, pattern in [('Source', '*.cs'), ('Localization', '*.json')]:
        source = folder if directory == 'Source' else folder / directory
        for path in source.glob(pattern):
            name = path.name.replace('LootValue', 'LootValuePlus')
            files[Path(directory) / name] = path.read_text(encoding='utf-8-sig').replace('LootValue', 'LootValuePlus').encode()
    return files


def read(path):
    return path.read_text(encoding='utf-8-sig').encode() if path.exists() else None


def merge_locale(old, new, local):
    # Independent strings can change on adjacent lines in both repositories.
    base, incoming, result = (json.loads(data) for data in (old, new, local))
    missing = object()
    for key in dict.fromkeys([*base, *incoming]):
        before = base.get(key, missing)
        after = incoming.get(key, missing)
        current = result.get(key, missing)
        if before == after or current == after:
            continue
        if current != before:
            return None
        if after is missing:
            del result[key]
        else:
            result[key] = after
    return (json.dumps(result, ensure_ascii=False, indent=2) + '\n').encode()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('tag')
    parser.add_argument('--checkout', type=Path, help='Use an existing upstream checkout for local verification')
    args = parser.parse_args()
    if not re.fullmatch(r'v\d+\.\d+\.\d+', args.tag):
        parser.error('Expected a stable GameHelper release tag')
    previous = json.loads((BASELINE / 'version.json').read_text(encoding='utf-8-sig'))
    if previous['tag'] == args.tag and not args.checkout:
        print('Already at', args.tag)
        return
    with tempfile.TemporaryDirectory() as temporary:
        temp = Path(temporary)
        checkout = args.checkout or temp / 'upstream'
        if not args.checkout:
            subprocess.run(['git', 'clone', '--depth', '1', '--branch', args.tag, '--sparse', UPSTREAM, str(checkout)], check=True)
            subprocess.run(['git', '-C', str(checkout), 'sparse-checkout', 'set', 'Plugins/LootValue'], check=True)
        commit = subprocess.check_output(['git', '-C', str(checkout), 'rev-parse', 'HEAD'], text=True).strip()
        incoming = normalized_files(checkout / 'Plugins' / 'LootValue')
        if not incoming or Path('Source/LootValuePlusCore.cs') not in incoming:
            raise SystemExit('Upstream source layout changed')
        old_files = {p.relative_to(BASELINE) for p in BASELINE.rglob('*') if p.is_file() and p.suffix in ('.cs', '.json') and p.name != 'version.json'}
        if previous['tag'] == args.tag:
            if previous['commit'] != commit or old_files != incoming.keys() or any(
                read(BASELINE / path) != data for path, data in incoming.items()
            ):
                raise SystemExit('Baseline does not match the supplied upstream checkout')
            print('Verified baseline', args.tag, commit)
            return
        updates, conflicts = {}, []
        for relative in sorted(old_files | incoming.keys()):
            old, new, local = read(BASELINE / relative), incoming.get(relative), read(ROOT / relative)
            if old == new:
                continue
            if local == old or local == new:
                updates[relative] = new
                continue
            if old is None or new is None or local is None:
                conflicts.append(str(relative))
                continue
            if relative.parts[0] == 'Localization' and relative.suffix == '.json':
                merged_locale = merge_locale(old, new, local)
                if merged_locale is None:
                    conflicts.append(str(relative))
                else:
                    updates[relative] = merged_locale
                continue
            for name, content in [('local', local), ('base', old), ('incoming', new)]:
                (temp / name).write_bytes(content)
            merged = subprocess.run(['git', 'merge-file', '-p', '--diff3', str(temp / 'local'), str(temp / 'base'), str(temp / 'incoming')], capture_output=True)
            if merged.returncode:
                conflicts.append(str(relative))
            else:
                updates[relative] = merged.stdout
        if conflicts:
            summary = os.getenv('GITHUB_STEP_SUMMARY')
            if summary:
                with open(summary, 'a', encoding='utf-8') as report:
                    report.write(f"### LootValue {previous['tag']} → {args.tag}\n\n")
                    report.write(f"Review the [upstream changes]({UPSTREAM.removesuffix('.git')}/compare/{previous['commit']}...{commit}) in these files:\n\n")
                    for path in conflicts:
                        report.write(f"- `{Path(path).as_posix()}`\n")
                    report.write("\nMerge the changes and update UpstreamBaseline together, then verify with ")
                    report.write(f"`python scripts/sync_upstream.py {args.tag} --checkout PATH_TO_UPSTREAM`.\n")
            raise SystemExit('Manual merge required; source untouched: ' + ', '.join(conflicts))
        for relative, data in updates.items():
            for destination, content in [(ROOT / relative, data), (BASELINE / relative, incoming.get(relative))]:
                if content is None:
                    destination.unlink(missing_ok=True)
                else:
                    destination.parent.mkdir(parents=True, exist_ok=True)
                    destination.write_bytes(content)
        (BASELINE / 'version.json').write_text(json.dumps({'tag': args.tag, 'commit': commit}, indent=2) + '\n', encoding='utf-8')
        print('Merged', args.tag, 'into LootValuePlus')


if __name__ == '__main__':
    main()
