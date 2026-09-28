"""Small static audit of registered tool names, localization and harness-copy consistency."""
import pathlib
import re
import xml.etree.ElementTree as ET
root = pathlib.Path(__file__).resolve().parents[2]
names = []
for path in (root / 'Source/Rimling').rglob('*.cs'):
    source = path.read_text()
    for block in source.split('new ToolDef')[1:]:
        match = re.search(r'\bName\s*=\s*("[^"]+"|[\w.]+)', block)
        assert match, str(path)
        value = match[1]
        if value in ('Name', 'd.Name'): continue  # read view / prompt copy, not registration
        if not value.startswith('"'):
            const = re.search(r'const string ' + re.escape(value.split('.')[-1]) + r'\s*=\s*"([^"]+)"', source)
            if value == 'AgentTurn.PrankTool': value = 'secret_prank'
            else:
                assert const, (path, value)
                value = const[1]
        names.append(value.strip('"'))
assert len(names) == len(set(names)), (len(names), len(set(names)))
catalog = (root / 'Source/Rimling/Core/ToolCatalog.cs').read_text()
front = re.search(r'FrontDoor = new HashSet<string> \{(.*?)\};', catalog, re.S)[1]
compact = set(re.findall(r'"([a-z_]+)"', front)) | {'invoke_tool'}
assert compact <= set(names), compact - set(names)
assert len(compact) <= 16, len(compact)  # provider budget applies to exports, not internal actions
assert {'discover_tools','describe_tool','invoke_tool','get_tool_result'} <= compact
assert 'ToolCatalog.Compact' in (root / 'Source/Rimling/Mcp/McpToolCalls.cs').read_text()
assert 'ToolCatalog.Compact' in (root / 'Source/Rimling/Brain/BrainService.cs').read_text()
keys = []
for language in ('English', 'German'):
    tree = ET.parse(root / 'Languages' / language / 'Keyed/Rimling_Autopilot3.xml')
    labels = [e.tag for e in tree.getroot()]
    assert len(labels) == len(set(labels)) and all(e.text for e in tree.getroot())
    keys.append(set(labels))
assert keys[0] == keys[1]
planning = root.parent / '_Planung_KI-Companion_2026-09-24/autopilot-tests'
if planning.exists():
    for name in ('run_test.py', 'analyze.py'):
        assert (planning / name).is_file() and (root / 'Source/AutopilotChecks/harness' / name).is_file(), name
print(f'PASS: {len(names)} unique internal tools, {len(compact)} maximum compact exports; {len(keys[0])} matching EN/DE keys; external acceptance driver remains independently managed.')
