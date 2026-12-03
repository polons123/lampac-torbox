(function () {
    'use strict';

    if (!window.Lampa || !Lampa.Listener || !Lampa.TMDB || window.lampyrisCubCache) return;
    window.lampyrisCubCache = true;

    Lampa.Listener.follow('request_before', function (event) {
        var request = event && event.params;
        if (!request || typeof request.url !== 'string' || request.post_data ||
            (request.headers && Object.keys(request.headers).length)) return;
        try {
            var source = new URL(request.url, window.location.href);
            if (!/^https?:$/.test(source.protocol) || source.username || source.password || source.port || source.hash) return;
            var feed = source.pathname;
            var list = /^(cub\.best|cub\.red)$/.test(source.hostname) && feed === '/api/collections/list';
            if (!list && (!/^(tmdb\.cub\.best|tmdb\.cub\.red)$/.test(source.hostname) ||
                !/^\/(?:top\/(?:fire|hundred)\/(?:movie|tv)|collections\/[1-9][0-9]{0,9})?$/.test(feed))) return;
            var query = new URLSearchParams();
            var allowed = true;
            source.searchParams.forEach(function (value, key) {
                if (key === 'email' && value === '') return;
                var page = key === 'page' && /^[1-9][0-9]{0,4}$/.test(value) && Number(value) <= 10000;
                var sort = !list && feed === '/' && key === 'sort' && /^(now_playing|latest)$/.test(value);
                var category = list && key === 'category' && value === 'new';
                if ((!page && !sort && !category) || query.has(key)) allowed = false;
                else query.set(key, value);
            });
            if (!allowed || (list && query.get('category') !== 'new')) return;
            // Штатный плагин TMDB определяет сервер Lampac и параметры его авторизации.
            var proxy = new URL(Lampa.TMDB.api('movie/popular'), window.location.href);
            if (!/\/tmdb\/api\/3\/movie\/popular$/.test(proxy.pathname) || proxy.username || proxy.password ||
                !(proxy.protocol === 'https:' || (proxy.protocol === 'http:' && proxy.origin === window.location.origin))) return;
            proxy.pathname = proxy.pathname.replace(/\/tmdb\/api\/3\/movie\/popular$/, list ? '/lampyris/cub-collections' : '/lampyris/cub' + feed);
            query.forEach(function (value, key) { proxy.searchParams.set(key, value); });
            request.url = proxy.href;
        } catch (_) { /* Старые клиенты продолжают обычный запрос Lampa. */ }
    });
})();
