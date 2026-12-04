'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { moveColumn, dropSlot, orderColumns } = require('../column-order.js');

const ORDER = ['a', 'b', 'c', 'd'];

test('a column moved left lands before the column in its slot', () => {
  assert.deepEqual(moveColumn(ORDER, 'c', 0), ['c', 'a', 'b', 'd']);
  assert.deepEqual(moveColumn(ORDER, 'd', 1), ['a', 'd', 'b', 'c']);
});

test('a column moved right lands before the column in its slot', () => {
  assert.deepEqual(moveColumn(ORDER, 'a', 2), ['b', 'a', 'c', 'd']);
  assert.deepEqual(moveColumn(ORDER, 'b', 4), ['a', 'c', 'd', 'b']);
});

test('dropping a column either side of itself leaves the order alone', () => {
  assert.deepEqual(moveColumn(ORDER, 'b', 1), ORDER);
  assert.deepEqual(moveColumn(ORDER, 'b', 2), ORDER);
});

test('moving leaves the original order untouched, and an unknown column changes nothing', () => {
  const order = [...ORDER];
  moveColumn(order, 'a', 3);
  assert.deepEqual(order, ORDER);
  assert.deepEqual(moveColumn(ORDER, 'z', 0), ORDER);
});

test('a slot past either end is clamped to that end', () => {
  assert.deepEqual(moveColumn(ORDER, 'c', -2), ['c', 'a', 'b', 'd']);
  assert.deepEqual(moveColumn(ORDER, 'a', 9), ['b', 'c', 'd', 'a']);
});

test('the drop slot counts the header centres left of the pointer', () => {
  const centres = [50, 150, 250];
  assert.equal(dropSlot(centres, 10), 0);
  assert.equal(dropSlot(centres, 120), 1);
  assert.equal(dropSlot(centres, 260), 3);
});

test('columns follow the chosen order, any it does not name going last in their own order', () => {
  const columns = ['a', 'b', 'c', 'd'].map((key) => ({ key }));
  assert.deepEqual(orderColumns(columns, ['c', 'a']).map((c) => c.key), ['c', 'a', 'b', 'd']);
  assert.deepEqual(columns.map((c) => c.key), ORDER);
});
