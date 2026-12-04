# GameDataManager（GDM）

`GameDataManager`（GDM）负责解析游戏地图区块，并在内存中缓存地图数据。所有模块必须通过 GDM 读取游戏地图数据。

需要 GDM 尚未缓存的信息时，先扩展 GDM 的区块解析和缓存逻辑，将所需信息保留在内存中，再新增 GDM 查询接口。调用模块通过该接口读取缓存结果。

地图文件和游戏归档的读取由 GDM 统一管理。开发时禁止在 GDM 之外新增临时打开文件获取地图信息的流程。

## Navigation data

\`GetRoadNavigation\` resolves a native road by UID and shares its immutable navigation attachment. It covers both values of \`ShowInUiMap\`. The forward and backward \`DirectedRoad\` values share one centerline through forward and reverse views. Lane offsets use the fixed native node order. Native country evidence can be undetermined at borders or when both endpoints omit the country. Numeric truck limits still combine the current country, class, urban state and applicable route signs at query time.

\`GetPrefabNavigation\` exposes the instance's PPD passages by entrance and exit node UID. GDM shares sampled paths, candidate lane paths and connections for each effective player-access configuration. The SDK route uses \`RouteEdge\` for ordered route geometry.

Run the official map audit with an ETS2 installation.

\`\`\`powershell
./scripts/audit-road-navigation.ps1 -GamePath '<ETS2 install>'
\`\`\`

| ETS2 1.62.3.3 | Outside UI map | Inside UI map |
| --- | ---: | ---: |
| Roads | 139,931 | 118,005 |
| Roads with zero lanes in both directions | 15,525 | 9 |
| Roads with widths measurable in both directions | 5,157 | 15,734 |
| Maximum directional width difference | 0 m | 8.88e-16 m |
| \`un11_nar\` direction speed-class fallbacks | 41 | 0 |
| \`ibe10\` direction offset-array fallbacks | 0 | 16 |
| \`blke10\` direction offset-array fallbacks | 4 | 3 |

The audit compares lane counts and variant selections against the mounted definitions. It also checks offset-array fallback, sample order, lane ranges and the 0.01 m tolerance. For an explicitly selected template that does not apply to the model, the base geometry is retained and its speed class is unknown. An unmatched default template uses the base definition.
