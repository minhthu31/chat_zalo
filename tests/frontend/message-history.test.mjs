import test from 'node:test';
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
const source = await readFile(new URL('../../frontend/wwwroot/js/message-history.js', import.meta.url), 'utf8');
const {bind, unbind} = await import('data:text/javascript;base64,' + Buffer.from(source).toString('base64'));
globalThis.requestAnimationFrame = callback => callback();
function element() {
 return {scrollTop: 0, scrollHeight: 1000, clientHeight: 200, addEventListener(_, cb) {this.listener=cb;}, removeEventListener(_, cb) {if(this.listener===cb)this.listener=null;}};
}
test('scrolling to top loads once and preserves viewport after prepend', async () => {
 const el=element(); let calls=0, release;
 const wait=new Promise(resolve=>release=resolve);
 bind(el,{async invokeMethodAsync(method){assert.equal(method,'LoadOlderFromScroll');calls++;await wait;el.scrollHeight=1400;}},'a',true,10);
 el.scrollTop=0;
 const first=el.listener(); await el.listener(); assert.equal(calls,1);
 release(); await first; assert.equal(el.scrollTop,400);
 unbind(el); assert.equal(el.listener,null);
});
test('disabled history does not load and conversation switch resets position', async () => {
 const el=element(); let calls=0;
 const receiver={async invokeMethodAsync(){calls++;}};
 bind(el,receiver,'a',false,10);el.scrollTop=0;await el.listener();assert.equal(calls,0);
 bind(el,receiver,'b',true,10);assert.equal(el.scrollTop,1000);
 unbind(el);
});

test('a new message from the current user scrolls to the bottom while reading history', async () => {
 const el = element();
 const receiver = {};
 bind(el, receiver, 'a', false, 10, 9);
 el.scrollTop = 300;
 await el.listener();
 el.scrollHeight = 1150;
 bind(el, receiver, 'a', false, 11, 11);
 assert.equal(el.scrollTop, 1150);

 el.scrollTop = 250;
 await el.listener();
 bind(el, receiver, 'a', false, 11, 11);
 assert.equal(el.scrollTop, 250);
});

test('incoming messages follow the bottom only if the reader was near it', async () => {
 const el = element();
 const receiver = {};
 bind(el, receiver, 'a', false, 10, 8);
 el.scrollTop = 300;
 await el.listener();
 el.scrollHeight = 1150;
 bind(el, receiver, 'a', false, 11, 8);
 assert.equal(el.scrollTop, 300);

 el.scrollTop = 940;
 await el.listener();
 el.scrollHeight = 1300;
 bind(el, receiver, 'a', false, 12, 8);
 assert.equal(el.scrollTop, 1300);
});

test('a pending history load does not undo scrolling to a sent message', async () => {
 const el = element();
 let finishLoad;
 const loading = new Promise(resolve => finishLoad = resolve);
 const receiver = {invokeMethodAsync: () => loading};
 bind(el, receiver, 'a', true, 10, 9);
 el.scrollTop = 0;
 const loadFromTop = el.listener();

 el.scrollHeight = 1200;
 bind(el, receiver, 'a', true, 11, 11);
 finishLoad();
 await loadFromTop;
 assert.equal(el.scrollTop, 1200);
});
