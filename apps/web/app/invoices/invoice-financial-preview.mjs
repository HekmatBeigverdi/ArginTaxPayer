// Pure, deterministic base-10 preview. All arithmetic uses BigInt and the
// official V7.9 whole-rial truncation rule (p23, Tables 40-44).
export function parseDecimal(text) {
  const value=String(text??"").trim();
  if (!/^(?:0|[1-9][0-9]*)(?:\.[0-9]+)?$/.test(value)) throw Error("invalid_decimal");
  const [whole,fraction=""]=value.split(".");
  if(fraction.length>20) throw Error("decimal_precision_limit");
  return {n:BigInt(whole+fraction),scale:fraction.length};
}
function power(n){return 10n**BigInt(n);}
function truncateRial(n,scale){return scale===0?n:n/power(scale);}
export function discountFromUnitPrice(quantity, discount) {
 const qty=parseDecimal(quantity), reduction=parseDecimal(discount);
 return truncateRial(qty.n*reduction.n,qty.scale+reduction.scale);
}
export function invoicePreview(lines){
 let gross=0n,discount=0n,vat=0n;
 for(const line of lines){
  const qty=parseDecimal(line.quantity),price=parseDecimal(line.unitPrice),
    rate=parseDecimal(line.vatRate||"0");
  const rowGross=truncateRial(qty.n*price.n,qty.scale+price.scale);
  let rowDiscount;
  if(line.rowDiscount != null) {
   const reduction=parseDecimal(line.rowDiscount);
   rowDiscount=truncateRial(reduction.n,reduction.scale);
  } else {
   const reduction=parseDecimal(line.discount);
   if(reduction.n*power(price.scale)>price.n*power(reduction.scale))throw Error("discount_exceeds_price");
   rowDiscount=truncateRial(qty.n*reduction.n,qty.scale+reduction.scale);
  }
  if(rowDiscount>rowGross)throw Error("discount_exceeds_price");
  const net=rowGross-rowDiscount;
  const divisor=power(rate.scale+2);
  const rowVat=(net*rate.n)/divisor;
  gross+=rowGross;discount+=rowDiscount;vat+=rowVat;
 }
 return {base:Number(gross),discount:Number(discount),
  vat:Number(vat),total:Number(gross-discount+vat)};
}
