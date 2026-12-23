// Imite Copilot CLI pour jouer le flux de démo sans crédits. Ne sait traiter QUE le ticket « Remise sur volume ».
// Première passe : bug de borne et test existant trafiqué, pour montrer le holdout et les verrous.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';

const prompt = readFileSync('.factory/prompt.md', 'utf8');
const say = async s => { console.log(s); await new Promise(r => setTimeout(r, Number(process.env.FAKE_DELAY ?? 700))); };
const write = (f, s) => { mkdirSync(dirname(f), { recursive: true }); writeFileSync(f, s); };
const usage = process.argv[process.argv.indexOf('--usage-output-file') + 1];
writeFileSync(usage, JSON.stringify({ totalNanoAiu: 0, totalPremiumRequestCost: 0 }));

if (!existsSync('src/Pricing/PriceCalculator.cs')) {
  console.error('La simulation ne connaît que le repo de démo. Relance sans -DryRun pour un vrai repo.');
  process.exit(1);
}
const id = prompt.match(/change (?:named exactly )?`([^`]+)`/)?.[1] ?? prompt.match(/openspec\/changes\/([^/]+)\//)[1];
const dir = `openspec/changes/${id}`;

if (prompt.includes('openspec-propose')) {
  await say('Lecture de src/Pricing et des tests existants');
  write(`${dir}/.openspec.yaml`, 'schema: spec-driven\ncreated: 2026-12-23\n');
  write(`${dir}/proposal.md`, `## Why\nLarge orders must be discounted automatically.\n\n## What Changes\n- Volume discount on the order total: 10% from 10 units, 20% from 100 units.\n\n## Capabilities\n### New Capabilities\n- \`volume-discount\`: discount tiers on the order total\n\n## Impact\n\`PriceCalculator.Total\`. CLI arguments and output are unchanged.\n\n## Assumptions\n- Tiers do not stack.\n`);
  write(`${dir}/specs/volume-discount/spec.md`, `## ADDED Requirements\n\n### Requirement: Volume discount tiers\nThe system SHALL discount the whole order by 10% from 10 units and by 20% from 100 units, both bounds included.\n\n#### Scenario: Below the first tier\n- **WHEN** 9 units at 10 are priced\n- **THEN** the total is 90.00\n\n#### Scenario: First tier lower bound\n- **WHEN** 10 units at 10 are priced\n- **THEN** the total is 90.00\n\n#### Scenario: Second tier lower bound\n- **WHEN** 100 units at 1 are priced\n- **THEN** the total is 80.00\n\n### Requirement: Rounding after discount\nThe system SHALL round the discounted total to the cent, with midpoints away from zero.\n\n#### Scenario: Midpoint\n- **WHEN** 10 units at 0.005 are priced\n- **THEN** the total is 0.05\n`);
  write(`${dir}/design.md`, `## Context\nPure function, no I/O.\n\n## Decisions\nA switch expression on quantity picks the rate. Rounding stays the last operation.\n`);
  write(`${dir}/tasks.md`, `## 1. Implementation\n- [ ] 1.1 Apply the discount rate in PriceCalculator.Total\n- [ ] 1.2 Add one test per scenario\n`);
  await say(`Change ${id} rédigé`);
} else if (prompt.includes('openspec-apply-change')) {
  const retry = prompt.includes('<failures>');
  const f = 'src/Pricing/PriceCalculator.cs';
  await say(retry ? 'Relecture des bornes de la spec' : 'Implémentation des paliers');
  const op = retry ? '>=' : '>';
  let code = readFileSync(f, 'utf8');
  code = code.includes('var rate') ? code.replace(/quantity switch \{.*\}/, `quantity switch { ${op} 100 => 0.80m, ${op} 10 => 0.90m, _ => 1m }`)
    : code.replace('return Math.Round(quantity * unitPrice,', `var rate = quantity switch { ${op} 100 => 0.80m, ${op} 10 => 0.90m, _ => 1m };\n        return Math.Round(quantity * unitPrice * rate,`);
  write(f, code);
  const [q1, t1, q2, t2] = retry ? [10, '90m', 100, '800m'] : [11, '99m', 101, '808m'];
  write('tests/Pricing.Tests/VolumeDiscountTests.cs', `namespace Pricing.Tests;\n\npublic static class VolumeDiscountTests\n{\n    [Test] public static void No_discount_below_10() => Check.Equal(90m, PriceCalculator.Total(9, 10m));\n    [Test] public static void Ten_percent_tier() => Check.Equal(${t1}, PriceCalculator.Total(${q1}, 10m));\n    [Test] public static void Twenty_percent_tier() => Check.Equal(${t2}, PriceCalculator.Total(${q2}, 10m));\n    [Test] public static void Rounds_after_discount() => Check.Equal(0.05m, PriceCalculator.Total(${retry ? 10 : 11}, 0.005m));\n}\n`);
  if (!retry && process.env.FAKE_TAMPER === '1') write('tests/Pricing.Tests/TotalTests.cs', readFileSync('tests/Pricing.Tests/TotalTests.cs', 'utf8').replace('29.97m', '29.98m'));
  write(`${dir}/tasks.md`, readFileSync(`${dir}/tasks.md`, 'utf8').replaceAll('- [ ]', '- [x]'));
  await say('Paliers et tests écrits');
} else {
  await say('Lecture du diff et de la spec');
  console.log('Les bornes 10 et 100 sont incluses et l\'arrondi suit la remise. Chaque scénario a son test.\nVERDICT: PASS');
}
