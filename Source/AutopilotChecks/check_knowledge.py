"""Lint all checked-in knowledge notes against registered tool names/declared parameters.

Structured recipes are also validated by ModKnowledgeLinter against the *live* exact
schema when read in-game. Prose references can only be checked conservatively: they
are advice, not executable recipes or evidence of verified mod gameplay.
"""
from pathlib import Path
import json
import re

ROOT = Path(__file__).resolve().parents[2]

def contracts():
    result = {}
    for file in (ROOT / 'Source/Rimling').rglob('*.cs'):
        source = file.read_text()
        for block in source.split('new ToolDef')[1:]:
            match = re.search(r'\bName\s*=\s*("[^"]+"|[\w.]+)', block)
            if not match: continue
            name = match[1]
            if name in ('Name', 'd.Name'): continue
            if name.startswith('"'): name = name.strip('"')
            elif name == 'AgentTurn.PrankTool': name = 'secret_prank'
            else:
                const = re.search(r'const string ' + re.escape(name.split('.')[-1]) + r'\s*=\s*"([^"]+)"', source)
                if not const: continue
                name = const[1]
            props = set(re.findall(r'\.Prop\("([^"]+)"', block))
            props |= set(re.findall(r'\\"([a-z_]+)\\"\s*:\s*\{\\"type\\"', block))
            props |= {'confirm','map_id','expected_map','expected_revision','expected_generation'}
            actions = re.search(r'\.Prop\("action",\s*Schema.Enum\("[^"]*"(.*?)\)', block, re.S)
            result[name] = {'props':props, 'actions':set(re.findall(r'"([^"]+)"', actions[1])) if actions else None}
    return result

def lint(doc, table):
    errors, warnings = [], []
    if not isinstance(doc.get('packageId'), str) or not doc['packageId']: errors.append('packageId missing')
    prose = doc.get('rimling','')
    if isinstance(prose,list): prose='\n'.join(prose)
    if 'type=ThingDef' in prose: errors.append('list_defs category cannot be CLR ThingDef')
    for word in set(re.findall(r'\b(?:get|set|list|manage|add|place|order|build|find|draft|take|retreat|modify|cancel|propose)_[a-z_]+\b',prose)):
        if word not in table: warnings.append('unrecognized prose tool: '+word)
    for recipe in doc.get('recipes',[]):
        name=recipe.get('tool'); args=recipe.get('args')
        if name not in table: errors.append('unknown recipe tool: '+str(name)); continue
        if not isinstance(args,dict): errors.append(name+': args must be object'); continue
        contract=table[name]
        for key in args:
            if key not in contract['props']: errors.append(name+': unknown declared parameter '+key)
        if 'action' in args and contract['actions'] and args['action'] not in contract['actions']:
            errors.append(name+': invalid action '+str(args['action']))
    return errors, warnings

def main():
    table=contracts(); errors=[]; warnings=[]; recipes=0; files=list((ROOT/'ModKnowledge').glob('*.json'))
    for file in files:
        try: doc=json.loads(file.read_text())
        except (ValueError,UnicodeError) as exc: errors.append(f'{file.name}: {exc}'); continue
        e,w=lint(doc,table); errors.extend(f'{file.name}: {x}' for x in e); warnings.extend(f'{file.name}: {x}' for x in w); recipes+=len(doc.get('recipes',[]))
    # Regression: misspelled tools, fields and actions must never pass as recipes.
    for bad in ({'tool':'made_up','args':{}},{'tool':'manage_storage','args':{'action':'teleport'}},{'tool':'manage_storage','args':{'action':'list','filterz':[]}}):
        assert lint({'packageId':'test','recipes':[bad]},table)[0],bad
    assert not errors,'\n'.join(errors)
    print(f'PASS: {len(files)} knowledge JSON files; {recipes} structured recipe contracts; {len(warnings)} legacy prose references require manual interpretation, not execution proof.')
    for warning in warnings: print('ADVISORY:',warning)

if __name__ == '__main__': main()
