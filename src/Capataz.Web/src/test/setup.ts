// Vitest test setup - mock browser globals for Node.js environment
import { vi } from 'vitest';

// Mock location
const mockLocation = {
  hash: '',
  pathname: '/',
  search: '',
  href: 'http://localhost/',
  origin: 'http://localhost',
  protocol: 'http:',
  host: 'localhost',
  hostname: 'localhost',
  port: '',
  assign: vi.fn(),
  replace: vi.fn(),
  reload: vi.fn(),
  toString: () => 'http://localhost/',
};

Object.defineProperty(globalThis, 'location', {
  value: mockLocation,
  writable: true,
  configurable: true,
});

// Mock history
Object.defineProperty(globalThis, 'history', {
  value: {
    replaceState: vi.fn(),
    pushState: vi.fn(),
    back: vi.fn(),
    forward: vi.fn(),
    go: vi.fn(),
    length: 1,
    scrollRestoration: 'auto',
    state: null,
  },
  writable: true,
  configurable: true,
});

// Mock document
const mockDocumentElement = {
  dataset: {},
  classList: {
    add: vi.fn(),
    remove: vi.fn(),
    contains: vi.fn(),
    toggle: vi.fn(),
  },
  setAttribute: vi.fn(),
  getAttribute: vi.fn(),
  removeAttribute: vi.fn(),
  style: {},
};

Object.defineProperty(globalThis, 'document', {
  value: {
    createElement: vi.fn(() => ({
      style: {},
      appendChild: vi.fn(),
      removeChild: vi.fn(),
      contains: vi.fn(),
      querySelector: vi.fn(),
      querySelectorAll: vi.fn(() => []),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      focus: vi.fn(),
      click: vi.fn(),
      setAttribute: vi.fn(),
      getAttribute: vi.fn(),
      removeAttribute: vi.fn(),
      classList: {
        add: vi.fn(),
        remove: vi.fn(),
        contains: vi.fn(),
        toggle: vi.fn(),
      },
      getBoundingClientRect: vi.fn(() => ({ top: 0, left: 0, bottom: 0, right: 0, width: 0, height: 0 })),
      scrollIntoView: vi.fn(),
      dataset: {},
    })),
    body: {
      appendChild: vi.fn(),
      removeChild: vi.fn(),
      contains: vi.fn(),
      dataset: {},
    },
    documentElement: mockDocumentElement,
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    activeElement: null,
    querySelector: vi.fn(),
    querySelectorAll: vi.fn(() => []),
  },
  writable: true,
  configurable: true,
});

// Mock window
Object.defineProperty(globalThis, 'window', {
  value: {
    innerWidth: 1024,
    innerHeight: 768,
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    scrollTo: vi.fn(),
    matchMedia: vi.fn(() => ({ matches: false, addEventListener: vi.fn(), removeEventListener: vi.fn() })),
    location: mockLocation,
    history: globalThis.history,
    document: globalThis.document,
    navigator: {
      userAgent: 'node.js',
    },
    HTMLElement: class HTMLElement {},
    Element: class Element {},
    Node: class Node {},
    Event: class Event {},
    KeyboardEvent: class KeyboardEvent {},
    PointerEvent: class PointerEvent {},
    MouseEvent: class MouseEvent {},
    requestAnimationFrame: vi.fn((cb) => setTimeout(cb, 16)),
    cancelAnimationFrame: vi.fn(),
    getComputedStyle: vi.fn(() => ({})),
  },
  writable: true,
  configurable: true,
});

// Mock URL.createObjectURL and revokeObjectURL
globalThis.URL.createObjectURL = vi.fn(() => 'blob:mock');
globalThis.URL.revokeObjectURL = vi.fn();

// Mock console methods to reduce noise
const originalConsoleError = console.error;
const originalConsoleWarn = console.warn;
console.error = (...args) => {
  if (typeof args[0] === 'string' && args[0].includes('act(...)')) return;
  originalConsoleError(...args);
};
console.warn = (...args) => {
  if (typeof args[0] === 'string' && args[0].includes('act(...)')) return;
  originalConsoleWarn(...args);
};
