(async () => {
    const route = (typeof settings !== "undefined" && settings.route) || "坠星山谷-风起地-七天神像";
    return await pathingScript.runBlackMapFile(`assets/${route}.json`);
})();
