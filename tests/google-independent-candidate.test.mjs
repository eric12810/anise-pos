import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
const start=pos.indexOf("document.querySelector('#google-search').onclick=()=>{");
const end=pos.indexOf("</script>",start);
assert.ok(start>0&&end>start);
const source=pos.slice(start,end);
function setup(provenance,locked=false){
  const fields={'#google-search':{},'#delivery-address':{value:'12'},'#delivery-address-2':{value:'Baker Street'}};
  const context={addressProvenance:provenance,addressSourceLocked:locked,independentAddressBeforeGoogle:null,
    manualPostcode:{value:'NW1 7AA'},document:{querySelector:key=>fields[key]},initialisePlaceSearch:()=>{}};
  vm.createContext(context);vm.runInContext(source,context);
  return {context,fields};
}
test('manual postcode and street are captured before Google opens',()=>{
  const {context,fields}=setup('TelephoneManual');
  fields['#google-search'].onclick();
  assert.equal(context.independentAddressBeforeGoogle,'NW1 7AA\n12\nBaker Street');
  fields['#delivery-address-2'].value='Google result';
  assert.equal(context.independentAddressBeforeGoogle,'NW1 7AA\n12\nBaker Street');
});
test('Google and saved/local sources do not become independent candidates',()=>{
  for(const [source,locked] of [['GooglePlaces',true],['LocalSuggestion',true],['TelephoneManual',true],['Unknown',false]]){
    const {context,fields}=setup(source,locked);fields['#google-search'].onclick();
    assert.equal(context.independentAddressBeforeGoogle,null);
  }
});
