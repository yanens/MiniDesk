from pathlib import Path
import struct, json, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
folder=root/'assets/icons'
svg=ET.parse(folder/'minidesk.svg').getroot()
assert svg.tag.endswith('svg') and svg.attrib['viewBox']=='0 0 256 256'
result={}
for file in folder.glob('*.ico'):
 data=file.read_bytes();reserved,kind,count=struct.unpack_from('<HHH',data)
 assert reserved==0 and kind==1
 sizes=[]
 for i in range(count):
  w,h,colors,reserved,planes,bits,length,offset=struct.unpack_from('<BBBBHHII',data,6+i*16)
  w=w or 256;h=h or 256;payload=data[offset:offset+length]
  assert payload[:8]==b'\x89PNG\r\n\x1a\n'
  assert struct.unpack_from('>II',payload,16)==(w,h)
  assert planes==1 and bits==32 and len(payload)==length
  sizes.append(w)
 assert sizes==([16,24,32,48,64,128,256] if file.name=='minidesk.ico' else [16,24,32,48])
 result[file.name]=sizes
for size in [16,24,32,48,64,128,256]:
 data=(folder/f'minidesk-{size}.png').read_bytes()
 assert struct.unpack_from('>II',data,16)==(size,size)
print(json.dumps({'svg':'PASS','pngSizes':'PASS','icoLayers':result},indent=2))
