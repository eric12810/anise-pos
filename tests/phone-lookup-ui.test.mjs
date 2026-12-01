import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
const start=pos.indexOf("document.querySelector('#customer-phone').addEventListener('input'");
const end=pos.indexOf('function setPostcodeSearchValue',start);
assert.ok(start>0&&end>start);
const source=pos.slice(start,end);

function setup(){
  const elements={
    '#customer-phone':{value:'',addEventListener(_type,handler){this.oninput=handler}},
    '#customer-name':{value:''},
    '#phone-lookup-status':{textContent:''},
  };
  const scheduled=[],lookups=[];
  const context={phoneLookupTimer:null,phoneLookupVersion:0,selectedCustomerId:null,selectedAddressId:null,
    selectedCustomerName:'',applySavedAddress:()=>{},clearSavedSelection:()=>{},
    document:{querySelector:key=>elements[key]},clearTimeout:()=>{},
    setTimeout:(callback,delay)=>{scheduled.push({callback,delay});return scheduled.length},
    lookupCustomer:phone=>lookups.push(phone)};
  vm.createContext(context);vm.runInContext(source,context);
  return {elements,scheduled,lookups};
}

test('incomplete local telephone number explains why no address can be reused',()=>{
  const {elements,scheduled}=setup();
  elements['#customer-phone'].value='1234567';
  elements['#customer-phone'].oninput({target:elements['#customer-phone']});
  assert.equal(scheduled.length,0);
  assert.match(elements['#phone-lookup-status'].textContent,/complete phone number/);
});

test('a complete UK number looks up the saved address',()=>{
  const {elements,scheduled,lookups}=setup();
  elements['#customer-phone'].value='07700900123';
  elements['#customer-phone'].oninput({target:elements['#customer-phone']});
  assert.equal(scheduled.length,1);
  assert.equal(scheduled[0].delay,500);
  scheduled[0].callback();
  assert.deepEqual(lookups,['07700900123']);
});

test('pasted +44 number becomes the equivalent complete UK number',()=>{
  const {elements,scheduled,lookups}=setup();
  elements['#customer-phone'].value='+44 7700 900123';
  elements['#customer-phone'].oninput({target:elements['#customer-phone']});
  assert.equal(elements['#customer-phone'].value,'07700900123');
  scheduled[0].callback();
  assert.deepEqual(lookups,['07700900123']);
});
