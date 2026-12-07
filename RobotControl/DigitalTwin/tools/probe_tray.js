const fs=require('fs');require('occt-import-js')().then(o=>{
const r=o.ReadStepFile(fs.readFileSync(process.argv[2]),{linearUnit:'millimeter',linearDeflection:0.1,angularDeflection:0.2});
const bb=m=>{const P=m.attributes.position.array;let mn=[1e9,1e9,1e9],mx=[-1e9,-1e9,-1e9];for(let k=0;k<P.length;k+=3)for(let a=0;a<3;a++){mn[a]=Math.min(mn[a],P[k+a]);mx[a]=Math.max(mx[a],P[k+a]);}return {mn:mn.map(v=>+v.toFixed(2)),mx:mx.map(v=>+v.toFixed(2)),tri:m.index.array.length/3};};
const mods=[];(function w(n){if(n.meshes&&n.meshes.length)mods.push([n.name,n.meshes]);(n.children||[]).forEach(w)})(r.root);
const want=new RegExp(process.argv[3]||'Workpiece-Tray|^R\dC\d|Vacuum|Flange|Part1|mg400');
for(const [n,idx] of mods) if(want.test(n)) for(const mi of idx) console.log(mi,n,JSON.stringify(bb(r.meshes[mi])));
});
