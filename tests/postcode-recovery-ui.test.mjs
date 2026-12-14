import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const html=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/postcode-streets.html'),'utf8');
const js=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/postcode-streets.js'),'utf8');
const recovery=js.slice(js.indexOf('let recoveryPreview=null;'));
function node(){return {children:[],textContent:'',value:'',hidden:false,disabled:false,
  append(...items){this.children.push(...items)},replaceChildren(...items){this.children=[...items]},setAttribute(name,value){this[name]=value}}}
function setup(){
  const ids=['recovery-message','recovery-rows','recovery-filter','recovery-search','recovery-selection','recovery-apply',
    'recovery-preview','recovery-stats','recovery-content','recovery-select-all','recovery-deselect-all','recovery-result'];
  const elements=Object.fromEntries(ids.map(id=>[id,node()]));
  elements['recovery-filter'].value='New';
  const preview={totalExamined:4,eligibleRecords:3,uniqueCombinations:2,existingMatches:1,newCombinations:1,
    suppressedCombinations:0,correctedCombinations:0,unknownProvenance:1,invalidOrAmbiguous:0,otherExcluded:0,
    candidates:[{postcode:'NW1 7AA',streetName:'Baker Street',key:'NW17AA|BAKER STREET',sources:['POS telephone'],supportingRecords:2,status:'New'},
      {postcode:'NW1 7AA',streetName:'High Street',key:'NW17AA|HIGH STREET',sources:['Saved address'],supportingRecords:1,status:'Existing'}]};
  const calls=[];
  const context={document:{querySelector:selector=>elements[selector.slice(1)],createElement:()=>node()},
    element:(tag,text)=>{const n=node();n.tag=tag;n.textContent=text??'';return n},
    api:async(path,options)=>{calls.push({path,options});return path==='/recovery-preview'?preview:{inserted:1,skipped:0,failed:0}},
    confirm:()=>true,load:async()=>{}};
  vm.createContext(context);vm.runInContext(recovery,context);
  return {elements,calls};
}

test('preview is read only and only new candidate selection is sent for recovery',async()=>{
  assert.match(html,/<summary>Recover historical streets<\/summary>/);
  const {elements,calls}=setup();
  await elements['recovery-preview'].onclick();
  assert.deepEqual(calls.map(x=>x.path),['/recovery-preview']);
  assert.equal(elements['recovery-content'].hidden,false);
  assert.equal(elements['recovery-rows'].children.length,1);
  elements['recovery-select-all'].onclick();
  assert.equal(elements['recovery-apply'].disabled,false);
  await elements['recovery-apply'].onclick();
  const apply=calls.find(x=>x.path==='/recover');
  assert.ok(apply);
  assert.deepEqual(JSON.parse(apply.options.body),{candidates:[{postcode:'NW1 7AA',streetName:'Baker Street'}]});
  assert.match(elements['recovery-result'].textContent,/Inserted: 1/);
});

test('existing entries cannot be selected',async()=>{
  const {elements}=setup();
  await elements['recovery-preview'].onclick();
  elements['recovery-filter'].value='All';elements['recovery-filter'].onchange();
  assert.equal(elements['recovery-rows'].children.length,2);
  assert.equal(elements['recovery-rows'].children[1].children[0].children[0].disabled,true);
  elements['recovery-deselect-all'].onclick();
  assert.equal(elements['recovery-apply'].disabled,true);
});
