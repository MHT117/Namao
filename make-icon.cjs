// Rasterize the original Namao mark at each Windows icon size.
const fs = require('node:fs'), zlib = require('node:zlib');
function word(n) { const b=Buffer.alloc(4);b.writeUInt32BE(n>>>0);return b; }
function chunk(name,b) {
  const data = Buffer.concat([Buffer.from(name),b]);
  let c = -1;
  for (const x of data) {
    c ^= x;
    for(let i=0;i<8;i++) c=(c>>>1)^((c&1)?0xedb88320:0);
  }
  return Buffer.concat([word(b.length),data,word(~c)]);
}
function png(n) {
  const data=Buffer.alloc(n*(1+4*n));
  const N=[[7,24],[7,8],[11,8],[20,18],[20,7],[24,7],[24,24],[20,24],[11,14],[11,24]];
  function inside(x,y) {
    let odd=false;
    for(let i=0,j=N.length-1;i<N.length;j=i++) {
      const [a,b]=N[j],[u,v]=N[i];
      if ((b>y)!=(v>y) && x<(u-a)*(y-b)/(v-b)+a) odd=!odd;
    }
    return odd;
  }
  for(let j=0;j<n;j++)for(let i=0;i<n;i++){
    let rgb=[0,0,0],count=0;
    for(let sj=0;sj<4;sj++)for(let si=0;si<4;si++){
      const x=(i+(si+.5)/4)*32/n,y=(j+(sj+.5)/4)*32/n;
      if(Math.hypot(Math.max(Math.abs(x-16)-8,0),Math.max(Math.abs(y-16)-8,0))>7.8)continue;
      const color=inside(x,y)?[4,27,23]:[99-y*2,255-y,151+y*1.25];
      count++;
      for(let k=0;k<3;k++)rgb[k]+=color[k];
    }
    const idx=j*(n*4+1)+1+i*4;
    if(count)for(let k=0;k<3;k++)data[idx+k]=Math.round(rgb[k]/count);
    data[idx+3]=Math.round(count/16*255);
  }
  return Buffer.concat([Buffer.from('89504e470d0a1a0a','hex'),chunk('IHDR',Buffer.concat([word(n),word(n),Buffer.from([8,6,0,0,0])])),chunk('IDAT',zlib.deflateSync(data)),chunk('IEND',Buffer.alloc(0))]);
}
const sizes=[16,24,32,48,64,128,256];
const header=Buffer.alloc(6+sizes.length*16);
header.writeUInt16LE(1,2);header.writeUInt16LE(sizes.length,4);
let offset=header.length;
const images=sizes.map((n,i)=>{
  const data=png(n), k=6+i*16;
  header[k]=header[k+1]=n%256;
  header.writeUInt16LE(1,k+4);header.writeUInt16LE(32,k+6);
  header.writeUInt32LE(data.length,k+8);header.writeUInt32LE(offset,k+12);offset+=data.length;
  if ([16,32,48,128].includes(n))fs.writeFileSync('browser/namao-'+n+'.png',data);
  return data;
});
fs.writeFileSync('Rill/Namao.ico',Buffer.concat([header,...images]));
