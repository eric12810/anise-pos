import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
const begin=pos.indexOf('function applySavedAddress('),end=pos.indexOf('function displayCustomer(',begin);
assert.ok(begin>0&&end>begin);

function setup(){
  const fields={'#delivery-address':{value:''},'#delivery-address-2':{value:''},'#delivery-instructions':{value:''},'#route-summary':{textContent:''}};
  const context={addressProvenance:'Unknown',addressSourceLocked:false,selectedAddressId:null,selectedPlace:null,routeVersion:0,
    state:{deliveryAddress:{}},savedSuggestions:{close(){}},switchToManualSearch(){},clearLocalLookup(){},
    document:{querySelector:key=>fields[key]},invalidateDeliveryQuote(){},setPostcodeSearchValue(){},markDeliveryEdited(){},renderSavedAddresses(){},saveDraft(){}};
  vm.createContext(context);vm.runInContext(pos.slice(begin,end),context);
  return {context,fields};
}

test('saved Google and historical unknown sources stay unchanged until a new blank address starts',()=>{
  const {context,fields}=setup();
  context.applySavedAddress({addressId:'g',addressProvenance:'GooglePlaces',postcode:'NW1 8ET',line1:'10 High Street'});
  assert.equal(context.addressProvenance,'GooglePlaces');assert.equal(context.addressSourceLocked,true);
  assert.equal(fields['#delivery-address'].value,'10 High Street');
  context.applySavedAddress({addressId:'old',postcode:'NW1 8ET',line1:'12 High Street'});
  assert.equal(context.addressProvenance,'Unknown');assert.equal(context.addressSourceLocked,true);
  context.applySavedAddress(null);
  assert.equal(context.addressProvenance,'TelephoneManual');assert.equal(context.addressSourceLocked,false);
});

test('saved manual and local suggestion sources retain their own classification',()=>{
  const {context}=setup();
  context.applySavedAddress({addressId:'m',addressProvenance:'TelephoneManual',postcode:'NW1 8ET',line1:'10 High Street'});
  assert.equal(context.addressProvenance,'TelephoneManual');
  context.applySavedAddress({addressId:'l',addressProvenance:'LocalSuggestion',postcode:'NW1 8ET',line1:'10 High Street'});
  assert.equal(context.addressProvenance,'LocalSuggestion');
});

test('editing a Google or unknown saved address never upgrades its source',()=>{
  const editStart=pos.indexOf('function addressFieldsChanged()'),editEnd=pos.indexOf("['#delivery-address'",editStart);
  assert.ok(editStart>0&&editEnd>editStart);
  for(const provenance of ['GooglePlaces','Unknown']){
    const {context,fields}=setup();
    context.applySavedAddress({addressId:'saved',addressProvenance:provenance,postcode:'NW1 8ET',line1:'10 High Street'});
    context.savedAddresses=[{addressId:'saved',line1:'10 High Street',postcode:'NW1 8ET'}];
    context.postcodeSearch={value:'NW1 8ET'};context.state.type='Collection';
    context.comparableAddress=parts=>`${parts.line1}|${parts.line2||''}|${parts.postcode}`;
    context.scheduleRoute=()=>{};
    vm.runInContext(pos.slice(editStart,editEnd),context);
    fields['#delivery-address'].value='12 High Street';
    context.addressFieldsChanged();
    assert.equal(context.selectedAddressId,null);
    assert.equal(context.addressProvenance,provenance);
    fields['#delivery-address'].value='14 High Street';
    context.addressFieldsChanged();
    assert.equal(context.addressProvenance,provenance);
  }
});
