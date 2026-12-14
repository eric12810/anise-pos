import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
function extract(begin,end){const start=pos.indexOf(begin),stop=pos.indexOf(end,start);assert.ok(start>0&&stop>start);return pos.slice(start,stop)}
const source=extract('function applySavedAddress(address){','function displayCustomer(')+
  extract('function comparableAddress(parts){',"['#delivery-address','#delivery-address-2']")+
  extract('function onPostcodeInput(){',"manualPostcode.addEventListener('input'");

function setup(){
  const ids=['delivery-address','delivery-address-2','delivery-instructions','route-summary','delivery-fee'];
  const elements=Object.fromEntries(ids.map(id=>[id,{value:'',textContent:'',checked:false}]));
  const manualPostcode={value:''};
  const counts={local:0,manual:0,quote:0,route:0,fee:0,fetch:0};
  const context={state:{type:'Delivery',deliveryAddress:{postcode:'',line1:'',line2:''}},manualPostcode,postcodeSearch:manualPostcode,
    addressProvenance:'Unknown',selectedAddressId:null,savedAddresses:[],selectedPlace:null,routeVersion:0,deliveryEditVersion:0,manualDeliveryFeeOverride:false,
    document:{querySelector:selector=>elements[selector.slice(1)]},
    switchToManualSearch:()=>counts.manual++,clearLocalLookup:()=>counts.local++,
    savedSuggestions:{close:()=>{}},renderSavedAddresses:()=>{},
    setPostcodeSearchValue:value=>{manualPostcode.value=value},invalidateDeliveryQuote:()=>{counts.fee++;elements['delivery-fee'].value='0.00';context.manualDeliveryFeeOverride=false},
    markDeliveryEdited:()=>context.deliveryEditVersion++,quoteDelivery:()=>counts.quote++,scheduleRoute:()=>counts.route++,saveDraft:()=>{},
    fetch:()=>{counts.fetch++;throw Error('Unexpected request')}
  };
  vm.createContext(context);vm.runInContext(source,context);
  return {context,elements,manualPostcode,counts};
}

test('saved address fills directly and editing it never claims independent provenance',()=>{
  const {context,elements,counts}=setup();
  const saved={addressId:'saved',postcode:'NW1 8ET',line1:'Flat 3',line2:'High Street',deliveryInstructions:'Use side door'};
  context.savedAddresses=[saved];context.applySavedAddress(saved);
  assert.equal(context.selectedAddressId,'saved');
  assert.equal(context.addressProvenance,'Unknown');
  assert.equal(elements['delivery-instructions'].value,'Use side door');
  assert.equal(counts.fetch,0);
  elements['delivery-address-2'].value='Other Street';
  context.addressFieldsChanged();
  assert.equal(context.selectedAddressId,null);
  assert.equal(context.addressProvenance,'Unknown');
  elements['delivery-address-2'].value='Another Street';
  context.addressFieldsChanged();
  assert.equal(context.addressProvenance,'Unknown');
  assert.equal(elements['delivery-instructions'].value,'');
  assert.ok(counts.fee>0&&counts.route>0);
});

test('new delivery address resets saved provenance and clears address details',()=>{
  const {context,elements,counts}=setup();
  context.applySavedAddress({addressId:'saved',postcode:'NW1 8ET',line1:'Flat 3',line2:'High Street',deliveryInstructions:'Old note'});
  elements['delivery-fee'].value='7.00';context.manualDeliveryFeeOverride=true;
  context.applySavedAddress(null);
  assert.equal(context.addressProvenance,'TelephoneManual');
  assert.equal(context.selectedAddressId,null);
  assert.equal(elements['delivery-address'].value,'');
  assert.equal(elements['delivery-address-2'].value,'');
  assert.equal(elements['delivery-instructions'].value,'');
  assert.equal(elements['delivery-fee'].value,'0.00');
  assert.equal(context.manualDeliveryFeeOverride,false);
  assert.equal(counts.fetch,0);
});

test('editing a Google or local suggestion does not turn it into independent data',()=>{
  const {context,elements}=setup();
  context.addressProvenance='GooglePlaces';
  elements['delivery-address-2'].value='Edited Google Street';
  context.addressFieldsChanged();
  context.onPostcodeInput();
  assert.equal(context.addressProvenance,'GooglePlaces');
  context.addressProvenance='LocalSuggestion';
  context.addressFieldsChanged();
  context.onPostcodeInput();
  assert.equal(context.addressProvenance,'LocalSuggestion');
});
