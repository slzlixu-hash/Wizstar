'use strict';

import { searchProducts } from '../tools/search.js';
import { searchByImage } from '../tools/image-search.js';
import { getOffer } from '../tools/offer.js';
import { checkLogin, login } from '../tools/login.js';
import { closeBrowser } from '../browser.js';

export function createPlaywrightTransport() {
  return {
    mode: 'playwright',
    effectiveMode: () => 'playwright',
    searchProducts: (args) => searchProducts(args),
    searchByImage: (args) => searchByImage(args),
    getOffer: (args) => getOffer(args),
    checkLogin: (args) => checkLogin(args),
    login: (args) => login(args),
    close: () => closeBrowser(),
  };
}
