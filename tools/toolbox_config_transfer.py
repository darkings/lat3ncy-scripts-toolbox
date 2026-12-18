"""Non-secret settings backup, preview and migration bridge.

Only allowlisted fields from configuration_schema, validated preferences and
non-secret controls are exported. Credentials, raw TOML, logs and unknown keys
never enter a bundle. Preview is always computed before any write.
"""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
import toolbox_configuration as config
import toolbox_preferences as prefs
import toolbox_controls as controls
from configuration_schema import MODULES

FORMAT_VERSION = 1
LIMIT = 262144
SECRET_MARKERS = ('secret', 'password', 'token', 'credential', 'access_key')
EXCLUDED_TRANSFER_KEYS = {
    ('rgb', 'hi75.exe'),
}


class TransferError(ValueError):
    pass


def _public(key: str) -> bool:
    return not any(marker in key.lower() for marker in SECRET_MARKERS)


def _transferable(module: str, key: str) -> bool:
    if not _public(key):
        return False
    if (module, key) in EXCLUDED_TRANSFER_KEYS:
        return False
    if key.endswith('.endpoint'):
        return False
    if module == 'ocr' and key.startswith('models.'):
        return False
    return True


def _migrate(payload: dict) -> dict:
    """Normalize legacy bundles; version 0 used sections with field lists."""
    version = payload.get('version')
    if version == 0:
        sections = payload.get('sections')
        if sections is None:
            sections = {}
        if not isinstance(sections, dict):
            raise TransferError('invalid_bundle')
        modules = {}
        for name, data in sections.items():
            if name not in MODULES or not isinstance(data, dict):
                continue
            raw_fields = data.get('fields')
            fields = {}
            if isinstance(raw_fields, dict):
                fields = {str(key): value for key, value in raw_fields.items()}
            elif isinstance(raw_fields, list):
                for field in raw_fields:
                    if isinstance(field, dict) and isinstance(field.get('key'), str):
                        fields[field['key']] = field.get('value')
            modules[name] = {'revision': data.get('revision', ''), 'config': MODULES[name]['path'],
                             'fields': fields, 'skipped': [], 'readonly': []}
        payload = {'version': 1, 'modules': modules,
                   'preferences': {'revision': '', 'values': {}},
                   'controls': {'revision': '', 'values': {}}}
    raw_modules = payload.get('modules')
    if not isinstance(raw_modules, dict):
        raise TransferError('invalid_bundle')
    for data in raw_modules.values():
        if not isinstance(data, dict):
            raise TransferError('invalid_bundle')
        fields = data.get('fields')
        if isinstance(fields, list):
            normalized = {}
            for field in fields:
                if isinstance(field, dict) and isinstance(field.get('key'), str):
                    normalized[field['key']] = field.get('value')
            data['fields'] = normalized
        elif not isinstance(fields, dict):
            raise TransferError('invalid_bundle')
    return payload


def load_payload(source) -> dict:
    if isinstance(source, (bytes, bytearray)):
        if len(source) > LIMIT:
            raise TransferError('bundle_too_large')
        try:
            source = source.decode('utf-8-sig')
        except UnicodeError:
            raise TransferError('invalid_bundle') from None
    if isinstance(source, str):
        try:
            source = json.loads(source)
        except ValueError:
            raise TransferError('invalid_bundle') from None
    if isinstance(source, dict) and source.get('status') == 'ok' and isinstance(source.get('bundle'), dict):
        source = source['bundle']
    if not isinstance(source, dict) or type(source.get('version')) is not int or source.get('version') not in (0, 1):
        raise TransferError('unsupported_version')
    source = _migrate(source)
    for key in ('modules', 'preferences', 'controls'):
        if key not in source or not isinstance(source[key], dict):
            raise TransferError('invalid_bundle')
    if not isinstance(source['preferences'].get('values', {}), dict):
        raise TransferError('invalid_bundle')
    if not isinstance(source['controls'].get('values', {}), dict):
        raise TransferError('invalid_bundle')
    return source


def export_payload() -> dict:
    modules = {}
    for name, spec in MODULES.items():
        snap = config.snapshot(name)
        fields, skipped = {}, []
        for field in snap['fields']:
            key = field['key']
            if not _transferable(name, key) or field['readonly']:
                skipped.append(key)
                continue
            fields[key] = field['value']
        modules[name] = {'revision': snap['revision'], 'config': spec['path'], 'fields': fields,
                         'skipped': skipped,
                         'readonly': [f['key'] for f in snap['fields'] if f['readonly']]}
    state = prefs.snapshot()
    preferences = {'revision': state['revision'],
                   'values': {section: {key: value for key, value in fields.items() if _public(key)}
                              for section, fields in state['values'].items()}}
    profile = controls.snapshot()
    profile_values = {key: value for key, value in profile['values'].items()
                      if key != 'version' and _public(key)}
    return {'version': FORMAT_VERSION,
            'created_utc': datetime.now(timezone.utc).isoformat(),
            'modules': modules,
            'preferences': preferences,
            'controls': {'revision': profile['revision'], 'values': profile_values}}


def _diff(scope: str, identifier: str, current: dict, incoming: dict, allowed=None) -> list:
    changes = []
    for key, value in incoming.items():
        if not _public(key):
            continue
        if scope == 'module' and not _transferable(identifier, key):
            continue
        if allowed is not None and key not in allowed:
            continue
        if key not in current or current[key] != value:
            changes.append({'scope': scope, 'id': identifier, 'key': key,
                            'current': current.get(key), 'incoming': value})
    return changes


def _preview_with_revisions(source) -> tuple[dict, dict]:
    payload = load_payload(source)
    changes, conflicts, notes = [], [], []
    revisions = {'modules': {}, 'preferences': '', 'controls': ''}
    for name, data in payload['modules'].items():
        if name not in MODULES:
            notes.append({'scope': 'module', 'id': name, 'reason': 'unknown_module_skipped'})
            continue
        current = config.snapshot(name)
        revisions['modules'][name] = current['revision']
        if data.get('revision') and data['revision'] != current['revision']:
            conflicts.append({'scope': 'module', 'id': name, 'reason': 'revision_changed'})
        allowed = {f['key'] for f in current['fields'] if not f['readonly'] and _transferable(name, f['key'])}
        module_changes = _diff('module', name,
                               {f['key']: f['value'] for f in current['fields']}, data['fields'], allowed)
        if module_changes:
            try:
                config.validate(name, {c['key']: c['incoming'] for c in module_changes})
            except config.ConfigurationError as error:
                conflicts.append({'scope': 'module', 'id': name, 'reason': str(error)})
        changes.extend(module_changes)
        for key in data['fields']:
            if key not in allowed:
                notes.append({'scope': 'module', 'id': name, 'key': key,
                              'reason': 'readonly_or_unknown_skipped'})

    state = prefs.snapshot()
    revisions['preferences'] = state['revision']
    pref_rev = payload['preferences'].get('revision')
    if pref_rev and pref_rev != state['revision']:
        conflicts.append({'scope': 'preferences', 'id': 'preferences', 'reason': 'revision_changed'})
    pref_pending = {}
    for section, fields in (payload['preferences'].get('values') or {}).items():
        if section not in state['values'] or not isinstance(fields, dict):
            notes.append({'scope': 'preferences', 'id': str(section), 'reason': 'unknown_section_skipped'})
            continue
        sec_changes = _diff('preferences', section, state['values'][section], fields,
                            set(state['values'][section]))
        if sec_changes:
            pref_pending[section] = {c['key']: c['incoming'] for c in sec_changes}
        changes.extend(sec_changes)
    if pref_pending:
        try:
            prefs.validate(pref_pending)
        except prefs.PreferenceError as error:
            conflicts.append({'scope': 'preferences', 'id': 'preferences', 'reason': str(error)})

    profile = controls.snapshot()
    revisions['controls'] = profile['revision']
    control_rev = payload['controls'].get('revision')
    if control_rev and control_rev != profile['revision']:
        conflicts.append({'scope': 'controls', 'id': 'controls', 'reason': 'revision_changed'})
    incoming_controls = {key: value for key, value in (payload['controls'].get('values') or {}).items()
                         if key in profile['values'] and key != 'version'}
    control_changes = _diff('controls', 'controls', profile['values'], incoming_controls,
                            set(incoming_controls))
    changes.extend(control_changes)
    merged = dict(profile['values'])
    merged.update(incoming_controls)
    try:
        if incoming_controls:
            controls.validate(incoming_controls, profile['values'])
        controls.check_conflicts(merged)
    except controls.ControlsError as error:
        reason = 'hotkey_conflict' if str(error).startswith('hotkey_conflict') else str(error)
        conflicts.append({'scope': 'controls', 'id': 'controls', 'reason': reason})

    report = {'version': FORMAT_VERSION, 'changes': changes, 'conflicts': conflicts, 'notes': notes,
              'summary': {'changes': len(changes), 'conflicts': len(conflicts), 'notes': len(notes)}}
    return report, revisions


def preview(source) -> dict:
    report, _ = _preview_with_revisions(source)
    return report


def apply(source) -> dict:
    payload = load_payload(source)
    report, revisions = _preview_with_revisions(payload)
    if report['conflicts']:
        raise TransferError('conflicts')
    applied = []
    for name in payload['modules']:
        if name not in MODULES:
            continue
        changes = {c['key']: c['incoming'] for c in report['changes']
                   if c['scope'] == 'module' and c['id'] == name}
        if changes:
            config.save(name, changes, revisions['modules'][name])
            applied.append({'scope': 'module', 'id': name, 'fields': len(changes)})
    pref_changes = {}
    for change in report['changes']:
        if change['scope'] == 'preferences':
            pref_changes.setdefault(change['id'], {})[change['key']] = change['incoming']
    if pref_changes:
        prefs.save(pref_changes, revisions['preferences'])
        applied.append({'scope': 'preferences', 'id': 'preferences', 'sections': len(pref_changes)})
    control_changes = {c['key']: c['incoming'] for c in report['changes'] if c['scope'] == 'controls'}
    if control_changes:
        controls.save(control_changes, revisions['controls'])
        applied.append({'scope': 'controls', 'id': 'controls', 'fields': len(control_changes)})
    return {'applied': applied, 'preview': report['summary']}


def main(argv=None) -> int:
    for stream in (sys.stdin, sys.stdout):
        if hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf-8')
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--export', action='store_true')
    mode.add_argument('--preview', metavar='FILE')
    mode.add_argument('--apply', metavar='FILE')
    args = parser.parse_args(argv)
    try:
        if args.export:
            result = export_payload()
        else:
            path = Path(args.preview or args.apply)
            if not path.is_file() or path.stat().st_size > LIMIT:
                raise TransferError('invalid_bundle')
            raw = path.read_bytes()
            result = {'status': 'ok', **({'preview': preview(raw)} if args.preview else {'result': apply(raw)})}
    except (ValueError, OSError, TypeError, KeyError, OverflowError, AttributeError) as error:
        code = str(error) if isinstance(error, TransferError) else 'transfer_unavailable'
        print(json.dumps({'status': 'error', 'code': code}, ensure_ascii=False))
        return 1
    print(json.dumps(result, ensure_ascii=False))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
