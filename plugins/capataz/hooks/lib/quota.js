// `GET /usage` of the Capataz server on this machine. Never leaves loopback; any failure is "no reading".
'use strict';

const http = require('node:http');
const https = require('node:https');

const DEFAULT_URL = 'http://127.0.0.1:5317/';
const TIMEOUT_MS = 400;
const MAX_BYTES = 1024 * 1024;

/** An unset value may arrive empty or as the literal placeholder, as in server/index.js. */
const setting = (value) => (value && value.trim() !== '' && !value.includes('${') ? value.trim() : null);

const isLoopback = (host) => host === 'localhost' || host === '[::1]' || /^127(\.\d{1,3}){3}$/.test(host);

/** The address of the usage list, or null when CAPATAZ_URL points to another machine. */
function usageUrl(env) {
  const base = setting(env.CAPATAZ_URL) || DEFAULT_URL;
  const url = new URL('usage', base.endsWith('/') ? base : `${base}/`);
  return (url.protocol === 'http:' || url.protocol === 'https:') && isLoopback(url.hostname) ? url : null;
}

/** The usage entries, or null. */
function fetchUsage(env = process.env) {
  return new Promise((resolve) => {
    let request;
    let timer;
    const done = (value) => {
      clearTimeout(timer);
      request?.destroy();
      resolve(value);
    };
    try {
      const url = usageUrl(env);
      if (!url) return done(null);
      const token = setting(env.CAPATAZ_TOKEN);
      const headers = token ? { Authorization: `Bearer ${token}` } : {};
      timer = setTimeout(() => done(null), TIMEOUT_MS);
      request = (url.protocol === 'https:' ? https : http).get(url, { headers, agent: false }, (response) => {
        if (response.statusCode !== 200) return done(null);
        const chunks = [];
        let size = 0;
        response.on('data', (chunk) => {
          size += chunk.length;
          if (size > MAX_BYTES) done(null);
          else chunks.push(chunk);
        });
        response.on('error', () => done(null));
        response.on('end', () => {
          try {
            const entries = JSON.parse(Buffer.concat(chunks).toString('utf8'));
            done(Array.isArray(entries) ? entries : null);
          } catch {
            done(null);
          }
        });
      });
      request.on('error', () => done(null));
    } catch {
      done(null);
    }
  });
}

module.exports = { fetchUsage, usageUrl };
