const encoder = new TextEncoder();

function crc32(data){
 let value=0xffffffff;
 for(const byte of data){value^=byte;for(let i=0;i<8;i++)value=(value>>>1)^((value&1)?0xedb88320:0);}
 return (value^0xffffffff)>>>0;
}
export function createStoredZip(entries){
 const parts=[],directory=[];let offset=0;
 const u16=(d,p,n)=>{d[p]=n&255;d[p+1]=(n>>>8)&255;};
 const u32=(d,p,n)=>{u16(d,p,n);u16(d,p+2,n>>>16);};
 for(const [name,body] of entries){
  const filename=encoder.encode(name),data=encoder.encode(body),crc=crc32(data);
  const local=new Uint8Array(30+filename.length);
  u32(local,0,0x04034b50);u16(local,4,20);u32(local,14,crc);
  u32(local,18,data.length);u32(local,22,data.length);u16(local,26,filename.length);
  local.set(filename,30);
  const central=new Uint8Array(46+filename.length);
  u32(central,0,0x02014b50);u16(central,4,20);u16(central,6,20);
  u32(central,16,crc);u32(central,20,data.length);u32(central,24,data.length);
  u16(central,28,filename.length);u32(central,42,offset);central.set(filename,46);
  directory.push(central);parts.push(local,data);offset+=local.length+data.length;
 }
 const size=directory.reduce((sum,item)=>sum+item.length,0);
 const footer=new Uint8Array(22);u32(footer,0,0x06054b50);
 u16(footer,8,entries.length);u16(footer,10,entries.length);
 u32(footer,12,size);u32(footer,16,offset);
 const bytes=new Uint8Array(offset+size+footer.length);
 let p=0;for(const part of [...parts,...directory,footer]){bytes.set(part,p);p+=part.length;}
 return bytes;
}
