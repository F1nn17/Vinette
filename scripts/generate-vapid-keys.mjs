#!/usr/bin/env node
// Prints a VAPID key pair for Web Push (Push:VapidPublicKey / Push:VapidPrivateKey), base64url without padding.
// The private key is a secret: put it in the environment or the config file, never in git.
import { generateKeyPairSync } from 'node:crypto';

const { publicKey, privateKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
const pub = publicKey.export({ format: 'jwk' });
const prv = privateKey.export({ format: 'jwk' });
const uncompressed = Buffer.concat([Buffer.from([4]), Buffer.from(pub.x, 'base64url'), Buffer.from(pub.y, 'base64url')]);

console.log(`VINETTE_Push__Enabled=true`);
console.log(`VINETTE_Push__VapidPublicKey=${uncompressed.toString('base64url')}`);
console.log(`VINETTE_Push__VapidPrivateKey=${prv.d}`);
console.log(`VINETTE_Push__Subject=mailto:admin@example.org`);
