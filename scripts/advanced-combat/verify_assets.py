"""Check source sounds, native feedback bindings, and actual build/package delivery."""
from pathlib import Path
import argparse, array, hashlib, json, re, sys, wave

root=Path(__file__).resolve().parents[2]
parser=argparse.ArgumentParser()
parser.add_argument('--output',action='append',default=[])
args=parser.parse_args()
errors=[]; sounds=[]; verified=0
source=root/'resources/sounds/advanced-combat'
code=(root/'Intersect.Client.Core/Interface/Game/GameInterface.AdvancedCombat.cs').read_text(encoding='utf-8-sig')
bindings=set(re.findall(r'"advanced-combat/([\w-]+\.wav)"',code))
files={p.name:p for p in source.glob('*.wav')}
if bindings!=set(files): errors.append('Sound files do not match combat feedback bindings')
for name,p in sorted(files.items()):
    with wave.open(str(p),'rb') as wav:
        channels,width,rate,frames=wav.getnchannels(),wav.getsampwidth(),wav.getframerate(),wav.getnframes()
        if width!=2: errors.append(f'{name}: expected PCM16'); continue
        samples=array.array('h',wav.readframes(frames))
        if sys.byteorder!='little': samples.byteswap()
        peak=max(map(abs,samples),default=0)
        if channels not in (1,2) or not 8000<=rate<=192000 or not 0.03<=frames/rate<=10 or not 0<peak<32767:
            errors.append(f'{name}: invalid duration/format or silent/clipped signal')
        sounds.append({'file':name,'seconds':round(frames/rate,3),'sample_rate':rate,'channels':channels,'peak':peak})
    for output in args.output:
        target=Path(output)/'resources/sounds/advanced-combat'/name
        if not target.is_file() or hashlib.sha256(target.read_bytes()).digest()!=hashlib.sha256(p.read_bytes()).digest():
            errors.append(f'Missing or different delivered sound: {target}')
        else: verified+=1
for manifest in (root/'.github/bundles').glob('*.json'):
    data=json.loads(manifest.read_text(encoding='utf-8-sig'))
    if not any(i.get('source')=='resources/sounds/advanced-combat/**' and i.get('target')=='Client and Editor/resources/sounds/advanced-combat' for i in data['includes']):
        errors.append(f'Missing advanced combat sound delivery: {manifest.name}')
print(json.dumps({'passed':not errors,'errors':errors,'sounds':sounds,'bindings':len(bindings),'delivered_files_verified':verified,
    'scope':'PCM, bindings and byte integrity; not an audio listening test.'},indent=2))
sys.exit(bool(errors))
