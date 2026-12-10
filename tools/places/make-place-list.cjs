// Rebuilds the app's built-in list of places (Backend/App/Services/Energy/Auto/PlaceNames.List.cs), which names the place a
// house's weather forecast was for. Coordinates come from Open-Meteo's name search (GeoNames data), so only public town
// names are sent: nothing about any house. Run from the repository root:
//   node tools/places/make-place-list.cjs
// It prints each UK pick with its county, to check that the right town of that name was taken.
const fs = require('fs');
const path = require('path');

const OUT = path.join(__dirname, '..', '..', 'Backend', 'App', 'Services', 'Energy', 'Auto', 'PlaceNames.List.cs');
const SEARCH = 'https://geocoding-api.open-meteo.com/v1/search';

// The UK's towns. "shown=searched" where the search spells a name differently.
const UK = `Aberdeen|Aberystwyth|Alnwick|Andover|Ashford|Aylesbury|Ayr|Banbury|Bangor|Barnsley|Barnstaple|Barrow-in-Furness|Basildon|
Basingstoke|Bath|Bedford|Belfast|Berwick-upon-Tweed|Beverley|Birmingham|Blackburn|Blackpool|Bodmin|Bolton|Boston|Bournemouth|
Bradford|Braintree|Brecon|Bridgend|Bridgwater|Bridlington|Brighton|Bristol|Burnley|Burton upon Trent=Burton-on-Trent|
Bury St Edmunds|Buxton|Caernarfon|Cambridge|Canterbury|Cardiff|Carlisle|Carmarthen|Chelmsford|Cheltenham|Chester|Chesterfield|
Chichester|Cirencester|Colchester|Coleraine|Corby|Coventry|Crawley|Crewe|Darlington|Derby|Derry=Londonderry|Doncaster|Dorchester|
Dover|Dumfries|Dundee|Durham|Eastbourne|Edinburgh|Elgin|Ely|Enniskillen|Exeter|Falmouth|Folkestone|Fort William|Galashiels|
Glasgow|Gloucester|Goole|Grantham|Great Yarmouth|Grimsby|Guildford|Halifax|Harlow|Harrogate|Hartlepool|Hastings|Haverfordwest|
Hawick|Hereford|Hexham|High Wycombe|Horsham|Huddersfield|Hull|Huntingdon|Inverness|Ipswich|Kendal|Kettering|Keswick|
Kidderminster|King's Lynn|Kirkcaldy|Kirkwall|Lancaster|Launceston|Leamington Spa=Royal Leamington Spa|Leeds|Leicester|Lerwick|
Lewes|Lichfield|Lincoln|Liverpool|Llandudno|Llandrindod Wells|London|Loughborough|Louth|Lowestoft|Ludlow|Luton|Macclesfield|
Maidenhead|Maidstone|Malton|Malvern|Mansfield|Margate|Market Harborough|Middlesbrough|Milton Keynes|Morpeth|
Newark-on-Trent=Newark on Trent|Newbury|Newcastle upon Tyne|Newport|Newquay|Newry|Newton Abbot|Northallerton|Northampton|
Norwich|Nottingham|Nuneaton|Oban|Omagh|Oswestry|Oxford|Paisley|Penrith|Penzance|Perth|Peterborough|Peterhead|Plymouth|
Pontefract|Poole|Portsmouth|Preston|Reading|Redditch|Reigate|Rhyl|Ripon|Rochdale|Romford|Rotherham|Rugby|Salisbury|Scarborough|
Scunthorpe|Selby|Sevenoaks|Sheffield|Shrewsbury|Skegness|Skipton|Sleaford|Slough|Solihull|Southampton|Southend-on-Sea|Southport|
St Albans|St Andrews|St Austell|St Helens|Stafford|Stevenage|Stirling|Stockport|Stoke-on-Trent|Stornoway|Stranraer|
Stratford-upon-Avon|Stroud|Sunderland|Swansea|Swindon|Tamworth|Taunton|Telford|Thetford|Thirsk|Thurso|Tonbridge|Torquay|Truro|
Tunbridge Wells=Royal Tunbridge Wells|Ullapool|Wakefield|Walsall|Warrington|Warwick|Watford|Wellingborough|Welshpool|
Weston-super-Mare|Weymouth|Whitby|Whitehaven|Wick|Wigan|Winchester|Wisbech|Woking|Wolverhampton|Worcester|Worksop|Worthing|
Wrexham|Yeovil|York`;

// Second towns of a name already listed, picked by their county.
const ALSO = [['Bangor', 'GB', 'Gwynedd'], ['Newport', 'GB', 'Isle of Wight']];

// Elsewhere: big cities, so that a home location left in another country is named.
const WORLD = `IM:Douglas|JE:St Helier=Saint Helier|IE:Dublin|IE:Cork|IE:Galway|NL:Amsterdam|NL:Rotterdam|BE:Brussels|LU:Luxembourg|
FR:Paris|FR:Lyon|FR:Marseille|DE:Berlin|DE:Hamburg|DE:Munich|DE:Frankfurt=Frankfurt am Main|DE:Cologne|ES:Madrid|ES:Barcelona|
PT:Lisbon|IT:Rome|IT:Milan|AT:Vienna|CH:Zurich=Zürich|CH:Geneva|CZ:Prague|PL:Warsaw|HU:Budapest|DK:Copenhagen|SE:Stockholm|
NO:Oslo|FI:Helsinki|GR:Athens|TR:Istanbul|RU:Moscow|UA:Kyiv|IS:Reykjavik|RO:Bucharest|BG:Sofia|RS:Belgrade|HR:Zagreb|LT:Vilnius|
LV:Riga|EE:Tallinn|US:New York|US:Washington|US:Boston|US:Chicago|US:Los Angeles|US:San Francisco|US:Seattle|US:Denver|US:Dallas|
US:Miami|US:Atlanta|CA:Toronto|CA:Montreal|CA:Vancouver|MX:Mexico City|BR:Sao Paulo=São Paulo|AR:Buenos Aires|EG:Cairo|NG:Lagos|
ZA:Johannesburg|ZA:Cape Town|KE:Nairobi|AE:Dubai|IL:Tel Aviv|IN:Delhi|IN:Mumbai|IN:Bengaluru|TH:Bangkok|SG:Singapore|
HK:Hong Kong|CN:Shanghai|CN:Beijing|JP:Tokyo|KR:Seoul|AU:Sydney|AU:Melbourne|NZ:Auckland`;

const split = (text) => text.split('|').map((entry) => entry.trim()).filter(Boolean);
const names = (entry) => {
  const [shown, searched] = entry.split('=');
  return { shown, searched: searched || shown };
};

async function search(name, country) {
  const res = await fetch(`${SEARCH}?name=${encodeURIComponent(name)}&count=20&language=en&countryCode=${country}`);
  if (!res.ok) throw new Error(`name search answered ${res.status} for ${name}`);
  return ((await res.json()).results || []).sort((a, b) => (b.population || 0) - (a.population || 0));
}

(async () => {
  const wanted = [
    ...split(UK).map((entry) => ({ ...names(entry), country: 'GB' })),
    ...ALSO.map(([name, country, county]) => ({ shown: name, searched: name, country, county })),
    ...split(WORLD).map((entry) => ({ ...names(entry.slice(3)), country: entry.slice(0, 2) })),
  ];

  const places = [];
  for (const { shown, searched, country, county } of wanted) {
    const results = await search(searched, country);
    // The biggest place of that name (or in that county); where none matches exactly, the biggest the search offers.
    const pick = county
      ? results.find((r) => r.admin2 === county || r.admin1 === county)
      : results.find((r) => r.name === searched) || results[0];
    if (!pick) throw new Error(`not found: ${searched} (${country}${county ? `, ${county}` : ''})`);
    places.push({ name: shown, country, lat: pick.latitude, lon: pick.longitude, county: pick.admin2 || pick.admin1 || '' });
  }

  places.sort((a, b) => (a.country === 'GB' ? 0 : 1) - (b.country === 'GB' ? 0 : 1) || a.name.localeCompare(b.name, 'en', { sensitivity: 'base' }));

  for (const p of places.filter((x) => x.country === 'GB')) {
    if (p.lat < 49.8 || p.lat > 61 || p.lon < -8.3 || p.lon > 1.8) throw new Error(`outside the UK: ${p.name}`);
  }

  const rows = [];
  let line = '       ';
  for (const p of places) {
    const entry = ` ("${p.name}", ${p.lat.toFixed(2)}, ${p.lon.toFixed(2)}),`;
    if (line.length + entry.length > 128) {
      rows.push(line);
      line = '       ';
    }
    line += entry;
  }
  rows.push(line);

  const code = `namespace HomeAssistant.Services.Energy.Auto;

internal static partial class PlaceNames
{
    // Made by tools/places/make-place-list.cjs: do not edit by hand. Town and city centres to two decimal places, from
    // GeoNames (CC BY 4.0, geonames.org) through Open-Meteo's name search. The UK's towns first, then cities elsewhere so that a home
    // location left in another country (Home Assistant's default is Amsterdam) is named.
    private static readonly (string Name, double Latitude, double Longitude)[] Places =
    [
${rows.join('\n')}
    ];
}
`;
  fs.writeFileSync(OUT, code.replace(/\n/g, '\r\n'));
  console.log(places.filter((p) => p.country === 'GB').map((p) => `${p.name}=${p.county}`).join('; '));
  console.log(`\n${places.length} places written`);
})();
