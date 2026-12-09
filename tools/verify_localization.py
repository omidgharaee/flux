from pathlib import Path
import xml.etree.ElementTree as E
import re
sets={}
for stem in ['src/DownloadManager.Core/Localization/Messages','src/DownloadManager.App/Localization/UiText']:
    pair=[]
    for suffix in ['', '.fa']:
        nodes=E.parse(stem+suffix+'.resx').getroot().findall('data')
        values={n.get('name'):n.findtext('value') for n in nodes}
        assert len(values)==len(nodes), 'Duplicate keys'
        pair.append(values)
    assert pair[0].keys()==pair[1].keys(), 'Resource key mismatch'
    for k in pair[0]:
        assert sorted(re.findall(r'\{\d+\}',pair[0][k]))==sorted(re.findall(r'\{\d+\}',pair[1][k])), k
    sets.update(pair[0])
for root in ['src/DownloadManager.App','src/DownloadManager.Core']:
    for p in Path(root).rglob('*'):
        if p.suffix not in ['.cs','.razor','.html'] or any(x in p.parts for x in ['obj','bin']): continue
        s=p.read_text(encoding='utf8')
        assert not re.search(r'[\u0600-\u06ff]',s), f'Inline Persian text: {p}'
        for k in re.findall(r'(?:L|UiText)\.(?:Get|Format)\("([^"]+)"',s): assert k in sets, (p,k)
print(f'PASS: {len(sets)} translation keys, resource parity, format placeholders and inline Persian text audit')
