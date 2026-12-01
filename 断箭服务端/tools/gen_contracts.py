#!/usr/bin/env python3
# gen_contracts.py — 断箭服务端重做 · 契约生成器（自包含，直接消费 dump.cs）
#
# 权威根: _work_db/il2cpp_1216/il2cppdump/dump.cs
#   （script.json 与 patch1119 哈希全等 C9FCC040… ⇒ 即现盘 1.2.2.1 构建，2026-11-27 钉死）
# 产物:   src/BaProto/Generated/{Contracts.g.cs, Enums.g.cs, MsgCodes.g.cs}
# 口径:   游戏侧 [ProtoContract]（ns 不以 GalaxyCoreCommon 开头）1:1 抄 ProtoMember tag；
#         框架类型（BaseMessage/GalaxyVector3/…）只引用 vendor DLL，不重定义。
# 判据:   计数审计（重解析产物 vs dump）＋ golden 交叉（RoomState 15 / ClientShortDeck 5 /
#         UnitInitData 37+4 / Map 5，出处 proto_room.md §6.1 / proto_battle.md §4，A 级）。
# 用法:   python gen_contracts.py [--dump PATH] [--out DIR]
# 退出码: 0=OK 1=审计红 2=解析错 3=golden 红

import io
import os
import re
import sys

HERE = os.path.dirname(os.path.realpath(__file__))
ROOT = os.path.dirname(HERE)  # 断箭服务端
DEFAULT_DUMP = os.path.join(os.path.dirname(ROOT), '_work_db', 'il2cpp_1216', 'il2cppdump', 'dump.cs')
DEFAULT_OUT = os.path.join(ROOT, 'src', 'BaProto', 'Generated')

PRIMS = {'bool', 'byte', 'sbyte', 'short', 'ushort', 'int', 'uint', 'long', 'ulong',
         'float', 'double', 'string', 'object', 'char', 'decimal', 'void'}
CONTAINERS = {'List', 'Dictionary', 'HashSet', 'ConcurrentDictionary', 'ConcurrentBag',
              'IList', 'IDictionary', 'ICollection', 'IEnumerable', 'SortedDictionary',
              'SortedSet', 'Queue', 'Stack', 'KeyValuePair', 'Nullable', 'ValueTuple', 'Tuple'}
EXTRA_ENUMS = ('ServerCommands', 'InternalMessageCodes', 'TimerType', 'SpawnType', 'ScenarioMessageCode', 'UserRoomStateCommand')

RE_NS = re.compile(r'^// Namespace:\s*(\S+)')
RE_TYPE = re.compile(
    r'^\s*(?:(?:public|internal|private|protected)\s+)?'
    r'(?:(?:static|sealed|abstract|readonly|partial)\s+)*'
    r'(class|struct|enum|interface)\s+([\w.]+)')
RE_CONST = re.compile(r'^\s*public const (\w+) (\w+) = (-?\d+);')
RE_FIELD = re.compile(r'^\s*(?:public|private|internal|protected)\s+(?:static\s+|readonly\s+)*(.+?)\s+(\w+)\s*;')
RE_PROP = re.compile(r'^\s*(?:public|internal)\s+(.+?)\s+(\w+)\s*\{\s*get')
RE_ATTR = re.compile(r'^\s*\[([^\]]+)\]')
RE_TDI = re.compile(r'TypeDefIndex:\s*(\d+)')


def parse_dump(path):
    types = []
    ns = ''
    attrs = []
    stack = []  # (type_record, depth, in_methods)
    with io.open(path, 'r', encoding='utf-8', errors='replace') as f:
        for lineno, line in enumerate(f, 1):
            raw = line.rstrip('\n')
            s = raw.strip()
            m = RE_NS.match(s)
            if m:
                ns = m.group(1)
                attrs = []
                continue
            if not stack:
                am = RE_ATTR.match(s)
                if am:
                    attrs.append(am.group(1))
                    continue
                tm = RE_TYPE.match(s)
                if tm:
                    kind, name = tm.group(1), tm.group(2)
                    base = ''
                    rest = s[tm.end():]
                    if rest.lstrip().startswith(':'):
                        base = rest.lstrip()[1:].split('//')[0].strip()
                    tdi = RE_TDI.search(s)
                    rec = {'ns': ns, 'name': name, 'kind': kind, 'base': base,
                           'attrs': attrs, 'fields': [], 'props': [], 'enumvals': [],
                           'under': 'int', 'line': lineno, 'tdi': int(tdi.group(1)) if tdi else 0}
                    types.append(rec)
                    stack.append([rec, 0, False])
                    attrs = []
                continue
            # inside a type body
            rec, depth, in_methods = stack[-1]
            if s == '// Methods':
                stack[-1][2] = True
            if not in_methods:
                am = RE_ATTR.match(s)
                if am:
                    attrs.append(am.group(1))
                else:
                    cm = RE_CONST.match(s)
                    pm = RE_PROP.match(s) if not cm else None
                    fm = RE_FIELD.match(s) if not cm and not pm and '{' not in s else None
                    if cm and rec['kind'] == 'enum':
                        rec['enumvals'].append((cm.group(2), int(cm.group(3))))
                        attrs = []
                    elif fm:
                        ftype, fname = fm.group(1).strip(), fm.group(2)
                        if fname == 'value__':
                            rec['under'] = ftype
                        elif not fname.startswith('<'):
                            rec['fields'].append({'name': fname, 'type': ftype, 'attrs': attrs, 'line': lineno})
                        attrs = []
                    elif pm:
                        ptype, pname = pm.group(1).strip(), pm.group(2)
                        if not pname.startswith('<'):
                            rec['props'].append({'name': pname, 'type': ptype, 'attrs': attrs, 'line': lineno})
                        attrs = []
                    elif s and not s.startswith('//') and not s.startswith('['):
                        attrs = []
            depth += raw.count('{') - raw.count('}')
            stack[-1][1] = depth
            if depth <= 0:
                stack.pop()
                attrs = []
    return types


def tag_of(attrs):
    for a in attrs:
        if a.startswith('ProtoMember('):
            return int(a[len('ProtoMember('):].split(')')[0].split(',')[0])
    return None


def inc_of(attrs):
    out = []
    for a in attrs:
        if a.startswith('ProtoInclude('):
            body = a[len('ProtoInclude('):]
            if body.endswith(')'):
                body = body[:-1]
            parts = body.split(',', 1)
            num = int(parts[0].strip())
            rest = parts[1].strip() if len(parts) > 1 else ''
            if rest.startswith('typeof(') and rest.endswith(')'):
                rest = rest[7:-1].strip()
            out.append((num, rest))
    return out


def has_attr(attrs, name):
    return any(a == name or a.startswith(name + '(') for a in attrs)


def members_of(t):
    ms = []
    for p in t['props']:
        k = tag_of(p['attrs'])
        if k is not None:
            ms.append({'tag': k, 'name': p['name'], 'type': p['type'], 'prop': True})
    for f in t['fields']:
        k = tag_of(f['attrs'])
        if k is not None:
            ms.append({'tag': k, 'name': f['name'], 'type': f['type'], 'prop': False})
    ms.sort(key=lambda m: m['tag'])
    return ms


def type_tokens(expr):
    toks, cur = [], ''
    i = 0
    while i < len(expr):
        ch = expr[i]
        if ch in '<>,':
            if cur:
                toks.append(cur); cur = ''
            toks.append(ch); i += 1; continue
        if ch == '[' and i + 1 < len(expr) and expr[i + 1] == ']':
            if cur:
                toks.append(cur); cur = ''
            toks.append('[]'); i += 2; continue
        if ch == ']':
            i += 1; continue
        if ch == ' ':
            if cur:
                toks.append(cur); cur = ''
            i += 1; continue
        if ch == '?' and cur:
            toks.append(cur + '?'); cur = ''; i += 1; continue
        cur += ch; i += 1
    if cur:
        toks.append(cur)
    return toks


def cplen(a, b):
    n = 0
    for x, y in zip(a.split('.'), b.split('.')):
        if x != y:
            break
        n += 1
    return n


def main(argv):
    dump, outdir = DEFAULT_DUMP, DEFAULT_OUT
    i = 0
    while i < len(argv):
        if argv[i] == '--dump':
            i += 1; dump = argv[i]
        elif argv[i] == '--out':
            i += 1; outdir = argv[i]
        i += 1
    if not os.path.isfile(dump):
        print('ERROR dump not found: ' + dump); return 2
    types = parse_dump(dump)
    print('parsed types=%d from %s' % (len(types), dump))

    game = [t for t in types if has_attr(t['attrs'], 'ProtoContract')
            and not t['ns'].startswith('GalaxyCoreCommon')]
    by_name = {}
    for t in game:
        if t['name'] in by_name:
            print('ERROR duplicate game contract: ' + t['name']); return 2
        by_name[t['name']] = t
    by_simple = {}
    for t in types:
        by_simple.setdefault(t['name'], []).append(t)
    enums = {}
    for t in types:
        if t['kind'] == 'enum':
            enums.setdefault(t['name'], []).append(t)
    nested_enums = {t['name']: t for t in types if t['kind'] == 'enum' and '.' in t['name']}

    plain_enums, nested_by_cont, unknown = {}, {}, set()
    ctx = ['']

    def qual(ns, name):
        return 'global::' + (ns + '.' if ns else '') + name

    def resolve(tok):
        if tok in ('<', '>', ',', '[]'):
            return tok
        base = tok.rstrip('?')
        suffix = '?' if tok.endswith('?') else ''
        if base in PRIMS or base in CONTAINERS:
            return tok
        if '.' in base and base in nested_enums:
            cont = base.rsplit('.', 1)[0]
            if cont in by_name:
                c = by_name[cont]
                ent = nested_enums[base]
                nested_by_cont.setdefault(cont, []).append(
                    {'simple': base.rsplit('.', 1)[1], 'under': ent['under'], 'vals': ent['enumvals']})
                return qual(c['ns'], cont) + '.' + base.rsplit('.', 1)[1] + suffix
            unknown.add(tok); return tok
        if base in by_name:
            return qual(by_name[base]['ns'], base) + suffix
        cands = by_simple.get(base) or []
        fw = [c for c in cands if c['ns'].startswith('GalaxyCoreCommon') and c['kind'] != 'enum']
        if fw:
            return qual(fw[0]['ns'], base) + suffix
        ecands = enums.get(base)
        if ecands:
            e = max(ecands, key=lambda c: cplen(c['ns'], ctx[-1]))
            plain_enums[(e['ns'], e['name'])] = e
            return qual(e['ns'], e['name']) + suffix
        unknown.add(tok); return tok

    def conv(expr):
        return ''.join(resolve(t) for t in type_tokens(expr))

    rendered = []
    exp_members = 0
    for t in game:
        ctx.append(t['ns'])
        ms = [{'tag': m['tag'], 'name': m['name'], 'type': conv(m['type']), 'prop': m['prop']}
              for m in members_of(t)]
        exp_members += len(ms)
        incs = [(n, conv(ty).strip()) for n, ty in inc_of(t['attrs'])]
        keep = []
        for p in (t['base'] or '').split(','):
            p = p.strip()
            if p == 'BaseMessage':
                keep.append('global::GalaxyCoreCommon.BaseMessage')
            elif p in by_name:
                keep.append(qual(by_name[p]['ns'], p))
        base = ' : ' + ', '.join(sorted(set(keep))) if keep else ''
        ctx.pop()
        rendered.append({'ns': t['ns'], 'name': t['name'], 'kind': t['kind'], 'base': base,
                         'members': ms, 'incs': incs})

    for extra in EXTRA_ENUMS:
        ecands = enums.get(extra)
        if not ecands:
            print('ERROR extra enum missing: ' + extra); return 2
        e = ecands[0]
        plain_enums[(e['ns'], e['name'])] = e

    if unknown:
        print('ERROR unresolved tokens: ' + ','.join(sorted(unknown))); return 2

    os.makedirs(outdir, exist_ok=True)
    NL = '\n'

    # ---- Contracts.g.cs ----
    lines = ['// <auto-generated>',
             '//   source   : _work_db/il2cpp_1216/il2cppdump/dump.cs (== 现盘 1.2.2.1, script.json 哈希钉死)',
             '//   generator: tools/gen_contracts.py（重生成，⛔ 手改）',
             '//   scope    : %d game-side ProtoContract types, %d ProtoMember tags' % (len(game), exp_members),
             '// </auto-generated>',
             'using System;', 'using System.Collections.Generic;', 'using System.Collections.Concurrent;', 'using ProtoBuf;', '']
    ns_order = sorted({r['ns'] for r in rendered})
    for ns in ns_order:
        lines += ['namespace ' + ns, '{']
        for r in rendered:
            if r['ns'] != ns:
                continue
            for num, tys in r['incs']:
                lines.append('    [ProtoInclude(%d, typeof(%s))]' % (num, tys))
            lines.append('    [ProtoContract]')
            kw = r['kind'] if r['kind'] in ('class', 'struct', 'interface') else 'class'
            lines.append('    public %s %s%s' % (kw, r['name'], r['base']))
            lines.append('    {')
            for ne in nested_by_cont.get(r['name'], []):
                lines.append('        public enum %s : %s' % (ne['simple'], ne['under']))
                lines.append('        {')
                for nm, val in ne['vals']:
                    lines.append('            %s = %d,' % (nm, val))
                lines.append('        }')
                lines.append('')
            if kw != 'interface':
                for m in r['members']:
                    lines.append('        [ProtoMember(%d)]' % m['tag'])
                    if m['prop']:
                        lines.append('        public %s %s { get; set; }' % (m['type'], m['name']))
                    else:
                        lines.append('        public %s %s;' % (m['type'], m['name']))
            lines += ['    }', '']
        lines += ['}', '']
    contracts_text = NL.join(lines)
    with io.open(os.path.join(outdir, 'Contracts.g.cs'), 'w', encoding='utf-8', newline='') as f:
        f.write(contracts_text)

    # ---- Enums.g.cs ----
    elines = ['// <auto-generated> by tools/gen_contracts.py（source: dump.cs）',
              'using System;', '']
    for ns_e, name_e in sorted(plain_enums.keys()):
        if ns_e.startswith('GalaxyCoreCommon'):
            continue  # 框架自带（vendor DLL），⛔ 不重定义（会影子冲突）
        e = plain_enums[(ns_e, name_e)]
        elines += ['namespace ' + ns_e, '{', '    public enum %s : %s' % (name_e, e['under']), '    {']
        for nm, val in e['enumvals']:
            elines.append('        %s = %d,' % (nm, val))
        elines += ['    }', '}', '']
    with io.open(os.path.join(outdir, 'Enums.g.cs'), 'w', encoding='utf-8', newline='') as f:
        f.write(NL.join(elines))

    # ---- MsgCodes.g.cs ----
    mlines = ['// <auto-generated> by tools/gen_contracts.py（source: dump.cs 枚举）', 'namespace BaProto.Generated;', '']
    for cls, ename in (('MsgCodes', 'ServerCommands'), ('InternalCodes', 'InternalMessageCodes')):
        e = next(v for k, v in plain_enums.items() if k[1] == ename)
        mlines += ['public static class ' + cls, '{']
        for nm, val in e['enumvals']:
            if 0 <= val <= 255:
                mlines.append('    public const byte %s = %d;' % (nm, val))
        mlines += ['}', '']
    with io.open(os.path.join(outdir, 'MsgCodes.g.cs'), 'w', encoding='utf-8', newline='') as f:
        f.write(NL.join(mlines))

    # ---- 审计：重解析产物 vs dump ----
    got, cur = {}, None
    for line in contracts_text.split(NL):
        s = line.strip()
        if s.startswith('public class ') or s.startswith('public struct ') or s.startswith('public interface '):
            cur = s.split(' ', 2)[2].replace(':', ' ').split()[0].strip()
            got.setdefault(cur, [])
            continue
        if s.startswith('[ProtoMember(') and cur is not None:
            got[cur].append(int(s[len('[ProtoMember('):].split(')')[0]))
    exp = {t['name']: sorted(m['tag'] for m in members_of(t)) for t in game}
    miss = [n for n in exp if n not in got]
    extra = [n for n in got if n not in exp]
    bad = [n for n in exp if n in got and sorted(got[n]) != exp[n]]
    gen_members = sum(len(v) for v in got.values())
    print('expected_types=%d generated_types=%d missing=%d extra=%d' % (len(exp), len(got), len(miss), len(extra)))
    print('expected_members=%d generated_members=%d tag_mismatch=%d' % (exp_members, gen_members, len(bad)))
    if miss:
        print('missing_list=' + ','.join(miss))
    if extra:
        print('extra_list=' + ','.join(extra))
    if bad:
        print('tag_mismatch_list=' + ','.join(bad))

    # ---- golden 交叉（A 级笔记读数，独立第二来源） ----
    golden = {
        'RoomState': list(range(1, 16)),                      # proto_room.md §6.1
        'ClientShortDeck': [1, 2, 3, 4, 5],                   # proto_room.md §6.1
        'Map': [1, 2, 3, 4, 5],                               # proto_room.md §6.1
        'UnitInitData': list(range(1, 38)) + [100, 101, 102, 103],  # proto_battle.md §4
        'GhostInitData': [1, 2],                              # proto_battle.md §5.3
    }
    gbad = []
    for name, tags in golden.items():
        if got.get(name) != tags:
            gbad.append('%s(exp=%s got=%s)' % (name, tags, got.get(name)))
    if gbad:
        print('GOLDEN MISMATCH: ' + ' | '.join(gbad))
    ok = not miss and not extra and not bad and gen_members == exp_members and not gbad
    print('enums=%d contracts=%s' % (len(plain_enums), os.path.join(outdir, 'Contracts.g.cs')))
    print('RESULT: ' + ('OK' if ok else 'FAILED'))
    return 0 if ok else (3 if gbad else 1)


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))