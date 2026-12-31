namespace Seiko.CommandLine;

// Help, option and doctor texts (ADR-0034), kept apart from the short
// status/hint catalog so each file stays reviewable. Every language carries
// the same keys; a missing key falls back to English in Loc.Lookup.
internal static partial class Loc
{
    private static readonly Dictionary<string, Dictionary<string, string[]>> TextCatalogs = new(
        StringComparer.Ordinal
    )
    {
        ["en"] = new(StringComparer.Ordinal)
        {
            ["cmd.tree"] = ["Show the dependency graph for a platform slice."],
            ["opt.list-installed"] = ["Only show the actually installed packages."],
            ["opt.list-locked"] = ["Only show locked packages."],
            ["opt.all-platforms"] = ["Query every platform covered by the lock."],
            ["opt.query-rid"] = ["Query one concrete platform RID."],
            ["opt.audit-installed"] = ["Audit the actually installed packages."],
            ["cmd.lock"] = ["Resolve and maintain seiko.lock.json without deploying."],
            ["opt.rid"] = ["Concrete target RID (repeatable)."],
            ["opt.universal"] = ["Remove an explicit target restriction and resolve all platforms."],
            ["opt.regenerate"] = ["Ignore the existing lock and coverage restriction and regenerate."],
            ["opt.check"] = ["Verify that the lock matches a fresh full solve without writing."],
            ["opt.no-sync"] = ["Update declarations and the lock without deploying or downloading artifacts."],
            ["lock-up-to-date"] = ["lock is up to date"],
            ["lock-unchanged"] = ["lock is unchanged"],
            ["lock-done"] = ["seiko.lock.json updated"],
            ["help.examples"] = ["Examples"],
            ["help.docs"] = ["Docs"],
            ["cmd.root"] = ["sk - Seiko package-based environment manager (sk is short for Seiko)"],
            ["cmd.init"] = ["Write a seiko.conf template."],
            ["cmd.sync"] = ["Resolve sei and deploy files into the install root."],
            ["cmd.add"] = ["Add a direct sei declaration and sync."],
            ["cmd.remove"] = ["Remove a direct sei declaration and sync."],
            ["cmd.update"] = ["Update direct declarations and sync."],
            ["cmd.list"] = ["Compare installed and locked sei by platform slice."],
            ["cmd.rollback"] = ["Restore a previous generation."],
            ["cmd.generation"] = ["Inspect deployment generations."],
            ["cmd.generation.list"] = ["List generations, newest first."],
            ["cmd.search"] =
            [
                "Search sei names, descriptions, and tags in the configured indexes.",
            ],
            ["cmd.info"] = ["Show project, versions, dependencies, and artifact counts."],
            ["cmd.doctor"] = ["Check the v3 lock, generation, managed files, store, and partial downloads."],
            ["cmd.check"] = ["Check the v3 lock, generation, managed files, store, and partial downloads (read-only)."],
            ["cmd.why"] = ["Explain dependency chains for a platform slice."],
            ["cmd.outdated"] = ["Report newer versions for a platform slice."],
            ["cmd.audit"] = ["Check locked or installed sei against advisories and retirement."],
            ["cmd.source"] = ["Manage configured sources."],
            ["cmd.source.list"] = ["List configured sources."],
            ["cmd.source.status"] = ["Check source reachability, index, and catalog."],
            ["cmd.source.add"] = ["Add a source."],
            ["cmd.source.remove"] = ["Remove a source."],
            ["cmd.config"] = ["Read or write install-root configuration."],
            ["cmd.config.get"] = ["Read a configuration value."],
            ["cmd.config.set"] = ["Write a configuration value."],
            ["cmd.cache"] = ["Inspect or clean the content-addressed store."],
            ["cmd.cache.status"] = ["Show store artifact and partial counts."],
            ["cmd.cache.verify"] = ["Verify stored artifacts."],
            ["cmd.cache.clean"] = ["Remove artifacts not referenced by this install root."],
            ["cmd.index"] = ["Inspect static index repositories."],
            ["cmd.index.verify"] = ["Validate an index directory or a sei-index.json file."],
            ["cmd.index.catalog"] = ["Generate catalog.json, or check it with --check."],
            ["cmd.completion"] = ["Print a shell completion script."],
            ["cmd.help"] = ["Show help."],
            ["opt.json"] = ["Emit machine-readable JSON."],
            ["opt.verbose"] = ["Show debug logs and full stack traces."],
            ["opt.quiet"] = ["Suppress progress and non-error output."],
            ["opt.offline"] =
            [
                "Use only locked, stored, and cached metadata; never touch the network.",
            ],
            ["opt.diagnostics"] = ["Show relation and constraint details."],
            ["opt.color"] =
            [
                "Colour output: auto (default), always, or never. NO_COLOR is honoured.",
            ],
            ["opt.root"] = ["Install root (defaults to the nearest seiko.conf)."],
            ["opt.store"] = ["Content-addressed store directory."],
            ["opt.proxy"] = ["HTTP proxy URL; defaults to the system proxy."],
            ["opt.jobs"] = ["Maximum concurrent HTTP requests (default 4)."],
            ["opt.dry-run"] = ["Resolve and print the plan without downloading or writing."],
            ["opt.adopt"] = ["Keep existing files and record them as adopted."],
            ["opt.force"] = ["Overwrite or delete conflicting existing files."],
            ["opt.reset-preserved"] =
            [
                "Replace files the package declares preserve with its own copy and manage them from now on.",
            ],
            ["opt.pre"] = ["Allow prerelease versions."],
            ["opt.frozen"] = ["Replay seiko.lock.json without resolving."],
            ["opt.locked"] = ["Fail if the lock is out of date."],
            ["opt.latest-installable"] =
            [
                "Pick the highest version that has an artifact for the resolved graph.",
            ],
            ["opt.allow-critical"] = ["Allow resolving versions with a critical advisory."],
            ["opt.latest"] = ["Rewrite direct ranges to the latest version."],
            ["opt.remove-names"] = ["Direct declarations to remove in the same operation."],
            ["opt.purge"] = ["Also delete config/seiko/<name>.conf and data/seiko/<name>/."],
            ["opt.to"] = ["Generation number to roll back to."],
            ["opt.rollback-dry-run"] =
            [
                "Show the diff to the target generation without changing anything.",
            ],
            ["opt.allow-rid-change"] =
            [
                "Allow rolling back to a generation deployed for a different RID.",
            ],
            ["opt.search-terms"] = ["Name, description, or tag fragments to search for."],
            ["opt.tag"] = ["Only sei with this exact tag."],
            ["opt.license"] = ["Only sei with this exact SPDX license."],
            ["opt.limit"] = ["Maximum number of results."],
            ["opt.versions"] = ["Show every version, not only notable ones."],
            ["opt.sei-name"] = ["Sei name."],
            ["opt.direct-name"] = ["Direct sei name."],
            ["opt.update-name"] = ["Direct sei name; all direct declarations when omitted."],
            ["opt.add-names"] = ["One or more sei names with optional @range."],
            ["opt.clean"] = ["Delete all partial downloads."],
            ["opt.security-only"] = ["Only report advisories, not yank or deprecation."],
            ["opt.fail-on"] = ["Exit 1 at this severity or worse: low, moderate, high, critical."],
            ["opt.source-id"] = ["Source id."],
            ["opt.source-status-id"] = ["Source ID (defaults to every source)."],
            ["opt.allow-host"] = ["Extra host allowed to receive the bearer token (repeatable)."],
            ["opt.mirror"] =
            [
                "Same-origin mirror index URL (repeatable, only when adding a source).",
            ],
            ["opt.source-index"] = ["Index URL or local path."],
            ["opt.config-key"] = ["Configuration key (rid)."],
            ["opt.config-value"] = ["Value; empty removes the key."],
            ["opt.index-path"] =
            [
                "Index directory or sei-index.json file (defaults to the current directory).",
            ],
            ["opt.check-artifacts"] =
            [
                "Download artifacts and verify size, SHA-256, and sei.json.",
            ],
            ["opt.strict"] = ["Treat warnings as errors."],
            ["opt.index-dir"] = ["Index directory (defaults to the current directory)."],
            ["opt.catalog-check"] = ["Only compare; exit 1 when the catalog is missing or stale."],
            ["opt.shell"] = ["bash, zsh, fish, or powershell."],
            ["doctor.root-busy"] =
            [
                "install root is in use by another process; run doctor again after it finishes",
            ],
            ["doctor.lock-missing"] = ["no lock; run `sk sync`"],
            ["doctor.lock-missing-entry"] = ["{0} is declared but not in the lock"],
            ["doctor.lock-direct"] = ["{0} is declared but locked as transitive"],
            ["doctor.invalid-range"] = ["invalid version range '{0}' for {1}"],
            ["doctor.lock-version"] = ["{0} locks {1}, which does not satisfy {2}"],
            ["doctor.lock-extra"] = ["{0} is direct in the lock but not declared"],
            ["doctor.lock-target"] = ["lock targets rid '{0}', but the config selects '{1}'"],
            ["doctor.store-digest"] = ["{0} has an invalid artifact digest"],
            ["doctor.store-busy"] =
            [
                "{0} {1} is being updated by another process; run doctor again",
            ],
            ["doctor.store-missing"] = ["{0} {1} is not in the store"],
            ["doctor.store-manifest"] = ["{0} {1} manifest does not match the lock"],
            ["doctor.deploy-missing-state"] = ["deployment state is missing; run `sk sync`"],
            ["doctor.deploy-state-invalid"] = ["invalid deployment state"],
            ["doctor.deploy-state-schema"] = ["unsupported deployment state schemaVersion {0}"],
            ["doctor.deploy-state-files"] = ["invalid deployment state: files is null"],
            ["doctor.deploy-record"] = ["deployed file {0} has no record"],
            ["doctor.deploy-missing-file"] = ["deployed file {0} is missing"],
            ["doctor.deploy-hash"] = ["deployed file {0} has changed"],
            ["doctor.transaction"] =
            [
                "an incomplete deployment transaction exists; run `sk sync` to roll it back",
            ],
            ["doctor.backup"] = ["leftover deployment backup; run `sk sync` or remove it"],
            ["doctor.partial"] =
            [
                "{0} partial download item; run `sk doctor --clean`",
                "{0} partial download items; run `sk doctor --clean`",
            ],
            ["doctor.staging"] =
            [
                "{0} interrupted extraction; run `sk doctor --clean`",
                "{0} interrupted extractions; run `sk doctor --clean`",
            ],
            ["doctor.staging-in-use"] =
            [
                "interrupted extraction is in use by another process; skipped",
            ],
            ["doctor.partial-in-use"] =
            [
                "partial download {0} is in use by another process; skipped",
            ],
            ["doctor.cleaned"] = ["cleaned {0} partial item", "cleaned {0} partial items"],
        },
        ["zh-Hans"] = new(StringComparer.Ordinal)
        {
            ["cmd.tree"] = ["显示某个平台切片的依赖图。"],
            ["opt.list-installed"] = ["只显示实际安装的包。"],
            ["opt.list-locked"] = ["只显示锁定的包。"],
            ["opt.all-platforms"] = ["查询锁覆盖的所有平台。"],
            ["opt.query-rid"] = ["查询指定的具体平台 RID。"],
            ["opt.audit-installed"] = ["审计实际安装的包。"],
            ["cmd.lock"] = ["求解并维护 seiko.lock.json，不部署。"],
            ["opt.rid"] = ["具体目标 RID（可重复）。"],
            ["opt.universal"] = ["解除显式目标限制并求解全部平台。"],
            ["opt.regenerate"] = ["忽略原锁及覆盖限制并重新生成。"],
            ["opt.check"] = ["验证锁与完整重新求解结果一致，不写入。"],
            ["opt.no-sync"] = ["只更新声明与锁，不部署、不下载构件。"],
            ["lock-up-to-date"] = ["锁已是最新"],
            ["lock-unchanged"] = ["锁未变化"],
            ["lock-done"] = ["已更新 seiko.lock.json"],
            ["help.examples"] = ["示例"],
            ["help.docs"] = ["文档"],
            ["cmd.root"] = ["sk - Seiko 基于包的环境管理器（sk 是 Seiko 的缩写）"],
            ["cmd.init"] = ["写入 seiko.conf 模板。"],
            ["cmd.sync"] = ["解析 sei 并把文件部署到安装根。"],
            ["cmd.add"] = ["添加直接 sei 声明并同步。"],
            ["cmd.remove"] = ["移除直接 sei 声明并同步。"],
            ["cmd.update"] = ["更新直接声明并同步。"],
            ["cmd.list"] = ["按平台切片对比实际安装与锁定的 sei。"],
            ["cmd.rollback"] = ["恢复到之前的代际。"],
            ["cmd.generation"] = ["查看部署代际。"],
            ["cmd.generation.list"] = ["按从新到旧列出代际。"],
            ["cmd.search"] = ["在已配置的索引中搜索 sei 名称、简介和标签。"],
            ["cmd.info"] = ["显示项目、版本、依赖和构件数量。"],
            ["cmd.doctor"] = ["检查 v3 锁、代际、受管理文件、存储和未完成下载。"],
            ["cmd.check"] = ["只读检查 v3 锁、代际、受管理文件、存储和未完成下载。"],
            ["cmd.why"] = ["解释平台切片中的依赖链。"],
            ["cmd.outdated"] = ["按平台切片报告有更新版本的 sei。"],
            ["cmd.audit"] = ["对照公告与退役状态检查锁定或实际安装的 sei。"],
            ["cmd.source"] = ["管理已配置的源。"],
            ["cmd.source.list"] = ["列出已配置的源。"],
            ["cmd.source.status"] = ["检查源的可达性、索引和 catalog。"],
            ["cmd.source.add"] = ["添加一个源。"],
            ["cmd.source.remove"] = ["移除一个源。"],
            ["cmd.config"] = ["读取或写入安装根配置。"],
            ["cmd.config.get"] = ["读取一个配置值。"],
            ["cmd.config.set"] = ["写入一个配置值。"],
            ["cmd.cache"] = ["查看或清理内容寻址存储。"],
            ["cmd.cache.status"] = ["显示存储中的构件与未完成下载数量。"],
            ["cmd.cache.verify"] = ["校验已存储的构件。"],
            ["cmd.cache.clean"] = ["删除未被此安装根引用的构件。"],
            ["cmd.index"] = ["查看静态索引仓库。"],
            ["cmd.index.verify"] = ["校验索引目录或 sei-index.json 文件。"],
            ["cmd.index.catalog"] = ["生成 catalog.json，或用 --check 检查。"],
            ["cmd.completion"] = ["输出 shell 补全脚本。"],
            ["cmd.help"] = ["显示帮助。"],
            ["opt.json"] = ["输出机器可读的 JSON。"],
            ["opt.verbose"] = ["显示调试日志和完整堆栈。"],
            ["opt.quiet"] = ["隐藏进度和非错误输出。"],
            ["opt.offline"] = ["只使用锁、存储和缓存中的元数据；不访问网络。"],
            ["opt.diagnostics"] = ["显示关系和约束详情。"],
            ["opt.color"] = ["输出颜色：auto（默认）、always 或 never。会遵守 NO_COLOR。"],
            ["opt.root"] = ["安装根（默认为最近的 seiko.conf）。"],
            ["opt.store"] = ["内容寻址存储目录。"],
            ["opt.proxy"] = ["HTTP 代理 URL；默认使用系统代理。"],
            ["opt.jobs"] = ["最大并发 HTTP 请求数（默认 4）。"],
            ["opt.dry-run"] = ["解析并打印计划，不下载、不写入。"],
            ["opt.adopt"] = ["保留现有文件并记录为已接管。"],
            ["opt.force"] = ["覆盖或删除冲突的现有文件。"],
            ["opt.reset-preserved"] =
            [
                "将包声明为 preserve 的文件替换为包内副本，并从此按受管文件处理。",
            ],
            ["opt.pre"] = ["允许预发布版本。"],
            ["opt.frozen"] = ["重放 seiko.lock.json，不再解析。"],
            ["opt.locked"] = ["锁过期时失败。"],
            ["opt.latest-installable"] = ["为解析后的依赖图选择有构件的最高版本。"],
            ["opt.allow-critical"] = ["允许解析带严重公告的版本。"],
            ["opt.latest"] = ["把直接范围改写为最新版本。"],
            ["opt.remove-names"] = ["同一操作中要移除的直接声明。"],
            ["opt.purge"] = ["同时删除 config/seiko/<name>.conf 和 data/seiko/<name>/。"],
            ["opt.to"] = ["要回滚到的代际编号。"],
            ["opt.rollback-dry-run"] = ["显示与目标代际的差异，不做任何改动。"],
            ["opt.allow-rid-change"] = ["允许回滚到以不同 RID 部署的代际。"],
            ["opt.search-terms"] = ["要搜索的名称、简介或标签片段。"],
            ["opt.tag"] = ["只匹配带此精确标签的 sei。"],
            ["opt.license"] = ["只匹配此精确 SPDX 许可证的 sei。"],
            ["opt.limit"] = ["结果数量上限。"],
            ["opt.versions"] = ["显示所有版本，而不只是值得注意的版本。"],
            ["opt.sei-name"] = ["sei 名称。"],
            ["opt.direct-name"] = ["直接 sei 名称。"],
            ["opt.update-name"] = ["直接 sei 名称；省略时更新所有直接声明。"],
            ["opt.add-names"] = ["一个或多个 sei 名称，可带 @范围。"],
            ["opt.clean"] = ["删除所有未完成下载。"],
            ["opt.security-only"] = ["只报告公告，不报告撤回或弃用。"],
            ["opt.fail-on"] = ["在此严重度或更高时退出 1：low、moderate、high、critical。"],
            ["opt.source-id"] = ["源 ID。"],
            ["opt.source-status-id"] = ["源 ID（默认为所有源）。"],
            ["opt.allow-host"] = ["额外允许接收 bearer token 的主机（可重复）。"],
            ["opt.mirror"] = ["同源镜像索引地址（可重复，仅添加源时指定）。"],
            ["opt.source-index"] = ["索引 URL 或本地路径。"],
            ["opt.config-key"] = ["配置键（rid）。"],
            ["opt.config-value"] = ["值；留空则删除该键。"],
            ["opt.index-path"] = ["索引目录或 sei-index.json 文件（默认为当前目录）。"],
            ["opt.check-artifacts"] = ["下载构件并校验大小、SHA-256 和 sei.json。"],
            ["opt.strict"] = ["把警告视为错误。"],
            ["opt.index-dir"] = ["索引目录（默认为当前目录）。"],
            ["opt.catalog-check"] = ["只比较；catalog 缺失或过期时退出 1。"],
            ["opt.shell"] = ["bash、zsh、fish 或 powershell。"],
            ["doctor.root-busy"] = ["安装根正被另一个进程使用；等它结束后再运行 doctor"],
            ["doctor.lock-missing"] = ["没有锁；运行 `sk sync`"],
            ["doctor.lock-missing-entry"] = ["{0} 已声明但不在锁中"],
            ["doctor.lock-direct"] = ["{0} 已声明但被锁为传递依赖"],
            ["doctor.invalid-range"] = ["{1} 的版本范围 '{0}' 无效"],
            ["doctor.lock-version"] = ["{0} 锁定为 {1}，不满足 {2}"],
            ["doctor.lock-extra"] = ["{0} 在锁中是直接依赖但未声明"],
            ["doctor.lock-target"] = ["锁的目标平台是 '{0}'，但配置选择的是 '{1}'"],
            ["doctor.store-digest"] = ["{0} 的构件摘要无效"],
            ["doctor.store-busy"] = ["{0} {1} 正被另一个进程更新；稍后重试 doctor"],
            ["doctor.store-missing"] = ["存储中没有 {0} {1}"],
            ["doctor.store-manifest"] = ["{0} {1} 的清单与锁不一致"],
            ["doctor.deploy-missing-state"] = ["缺少部署状态；运行 `sk sync`"],
            ["doctor.deploy-state-invalid"] = ["部署状态无效"],
            ["doctor.deploy-state-schema"] = ["不支持的部署状态 schemaVersion {0}"],
            ["doctor.deploy-state-files"] = ["部署状态无效：files 为 null"],
            ["doctor.deploy-record"] = ["已部署文件 {0} 没有记录"],
            ["doctor.deploy-missing-file"] = ["已部署文件 {0} 缺失"],
            ["doctor.deploy-hash"] = ["已部署文件 {0} 已改变"],
            ["doctor.transaction"] = ["存在未完成的部署事务；运行 `sk sync` 回滚"],
            ["doctor.backup"] = ["残留的部署备份；运行 `sk sync` 或删除它"],
            ["doctor.partial"] = ["{0} 个未完成的下载项；运行 `sk doctor --clean`"],
            ["doctor.staging"] = ["{0} 个中断的解压；运行 `sk doctor --clean`"],
            ["doctor.staging-in-use"] = ["中断的解压正被另一个进程使用；已跳过"],
            ["doctor.partial-in-use"] = ["未完成的下载 {0} 正被另一个进程使用；已跳过"],
            ["doctor.cleaned"] = ["已清理 {0} 个未完成项"],
        },
        ["fr"] = new(StringComparer.Ordinal)
        {
            ["cmd.tree"] = ["Show the dependency graph for a platform slice."],
            ["opt.list-installed"] = ["Only show the actually installed packages."],
            ["opt.list-locked"] = ["Only show locked packages."],
            ["opt.all-platforms"] = ["Query every platform covered by the lock."],
            ["opt.query-rid"] = ["Query one concrete platform RID."],
            ["opt.audit-installed"] = ["Audit the actually installed packages."],
            ["cmd.lock"] = ["Résoudre et maintenir seiko.lock.json sans déployer."],
            ["opt.rid"] = ["RID cible concret (répétable)."],
            ["opt.universal"] = ["Supprimer la restriction de cible explicite et résoudre toutes les plateformes."],
            ["opt.regenerate"] = ["Ignorer le verrou existant et la restriction de couverture, puis régénérer."],
            ["opt.check"] = ["Vérifier que le verrou correspond à une nouvelle résolution complète sans écrire."],
            ["opt.no-sync"] = ["Mettre à jour les déclarations et le verrou sans déployer ni télécharger d’artefacts."],
            ["lock-up-to-date"] = ["le verrou est à jour"],
            ["lock-unchanged"] = ["le verrou est inchangé"],
            ["lock-done"] = ["seiko.lock.json mis à jour"],
            ["help.examples"] = ["Exemples"],
            ["help.docs"] = ["Documentation"],
            ["cmd.root"] =
            [
                "sk - gestionnaire de paquets généraliste Seiko (sk est l'abréviation de Seiko)",
            ],
            ["cmd.init"] = ["Écrire un modèle seiko.conf."],
            ["cmd.sync"] =
            [
                "Résoudre les sei et déployer les fichiers dans la racine d'installation.",
            ],
            ["cmd.add"] = ["Ajouter une déclaration sei directe et synchroniser."],
            ["cmd.remove"] = ["Retirer une déclaration sei directe et synchroniser."],
            ["cmd.update"] = ["Mettre à jour les déclarations directes et synchroniser."],
            ["cmd.list"] = ["Lister les sei installés d'après le verrou."],
            ["cmd.rollback"] = ["Restaurer une génération précédente."],
            ["cmd.generation"] = ["Inspecter les générations de déploiement."],
            ["cmd.generation.list"] =
            [
                "Lister les générations, de la plus récente à la plus ancienne.",
            ],
            ["cmd.search"] =
            [
                "Rechercher des noms, descriptions et étiquettes de sei dans les index configurés.",
            ],
            ["cmd.info"] =
            [
                "Afficher le projet, les versions, les dépendances et le nombre d'artefacts.",
            ],
            ["cmd.doctor"] =
            [
                "Vérifier le verrou, le stockage, le déploiement et les téléchargements partiels.",
            ],
            ["cmd.check"] =
            [
                "Vérifier le verrou, le stockage, le déploiement et les téléchargements partiels.",
            ],
            ["cmd.why"] = ["Expliquer pourquoi un sei figure dans le graphe de dépendances."],
            ["cmd.outdated"] = ["Signaler les sei qui ont des versions plus récentes."],
            ["cmd.audit"] = ["Vérifier les sei installés par rapport aux avis et aux retraits."],
            ["cmd.source"] = ["Gérer les sources configurées."],
            ["cmd.source.list"] = ["Lister les sources configurées."],
            ["cmd.source.status"] =
            [
                "Vérifier l'accessibilité, l'index et le catalogue d'une source.",
            ],
            ["cmd.source.add"] = ["Ajouter une source."],
            ["cmd.source.remove"] = ["Retirer une source."],
            ["cmd.config"] = ["Lire ou écrire la configuration de la racine d'installation."],
            ["cmd.config.get"] = ["Lire une valeur de configuration."],
            ["cmd.config.set"] = ["Écrire une valeur de configuration."],
            ["cmd.cache"] = ["Inspecter ou nettoyer le stockage adressé par contenu."],
            ["cmd.cache.status"] =
            [
                "Afficher le nombre d'artefacts et de téléchargements partiels du stockage.",
            ],
            ["cmd.cache.verify"] = ["Vérifier les artefacts stockés."],
            ["cmd.cache.clean"] =
            [
                "Supprimer les artefacts non référencés par cette racine d'installation.",
            ],
            ["cmd.index"] = ["Inspecter les dépôts d'index statiques."],
            ["cmd.index.verify"] = ["Valider un répertoire d'index ou un fichier sei-index.json."],
            ["cmd.index.catalog"] = ["Générer catalog.json, ou le vérifier avec --check."],
            ["cmd.completion"] = ["Afficher un script de complétion de shell."],
            ["cmd.help"] = ["Afficher l'aide."],
            ["opt.json"] = ["Émettre du JSON lisible par machine."],
            ["opt.verbose"] = ["Afficher les journaux de débogage et les traces complètes."],
            ["opt.quiet"] = ["Supprimer la progression et la sortie non destinée aux erreurs."],
            ["opt.offline"] =
            [
                "N'utiliser que les métadonnées verrouillées, stockées et en cache ; ne jamais accéder au réseau.",
            ],
            ["opt.diagnostics"] = ["Afficher les détails des relations et des contraintes."],
            ["opt.color"] =
            [
                "Couleur de la sortie : auto (par défaut), always ou never. NO_COLOR est respecté.",
            ],
            ["opt.root"] = ["Racine d'installation (par défaut : le seiko.conf le plus proche)."],
            ["opt.store"] = ["Répertoire du stockage adressé par contenu."],
            ["opt.proxy"] = ["URL du proxy HTTP ; par défaut, le proxy système."],
            ["opt.jobs"] = ["Nombre maximal de requêtes HTTP simultanées (par défaut 4)."],
            ["opt.dry-run"] = ["Résoudre et afficher le plan sans télécharger ni écrire."],
            ["opt.adopt"] = ["Conserver les fichiers existants et les enregistrer comme adoptés."],
            ["opt.force"] = ["Écraser ou supprimer les fichiers existants en conflit."],
            ["opt.reset-preserved"] =
            [
                "Remplacer par la copie du paquet les fichiers déclarés preserve et les gérer désormais.",
            ],
            ["opt.pre"] = ["Autoriser les préversions."],
            ["opt.frozen"] = ["Rejouer seiko.lock.json sans résoudre."],
            ["opt.locked"] = ["Échouer si le verrou est obsolète."],
            ["opt.latest-installable"] =
            [
                "Choisir la version la plus élevée ayant un artefact pour le graphe résolu.",
            ],
            ["opt.allow-critical"] = ["Autoriser la résolution de versions avec un avis critique."],
            ["opt.latest"] = ["Réécrire les plages directes vers la dernière version."],
            ["opt.remove-names"] = ["Déclarations directes à retirer dans la même opération."],
            ["opt.purge"] = ["Supprimer aussi config/seiko/<name>.conf et data/seiko/<name>/."],
            ["opt.to"] = ["Numéro de génération vers lequel revenir."],
            ["opt.rollback-dry-run"] =
            [
                "Afficher le diff vers la génération cible sans rien modifier.",
            ],
            ["opt.allow-rid-change"] =
            [
                "Autoriser le retour vers une génération déployée pour un autre RID.",
            ],
            ["opt.search-terms"] =
            [
                "Fragments de nom, de description ou d'étiquette à rechercher.",
            ],
            ["opt.tag"] = ["Uniquement les sei avec cette étiquette exacte."],
            ["opt.license"] = ["Uniquement les sei avec cette licence SPDX exacte."],
            ["opt.limit"] = ["Nombre maximal de résultats."],
            ["opt.versions"] = ["Afficher toutes les versions, pas seulement les notables."],
            ["opt.sei-name"] = ["Nom du sei."],
            ["opt.direct-name"] = ["Nom du sei direct."],
            ["opt.update-name"] = ["Nom du sei direct ; toutes les déclarations directes si omis."],
            ["opt.add-names"] = ["Un ou plusieurs noms de sei avec une plage @ facultative."],
            ["opt.clean"] = ["Supprimer tous les téléchargements partiels."],
            ["opt.security-only"] =
            [
                "Ne signaler que les avis, pas les retraits ni les dépréciations.",
            ],
            ["opt.fail-on"] =
            [
                "Sortir avec 1 à cette gravité ou pire : low, moderate, high, critical.",
            ],
            ["opt.source-id"] = ["Identifiant de la source."],
            ["opt.source-status-id"] =
            [
                "Identifiant de la source (par défaut : toutes les sources).",
            ],
            ["opt.allow-host"] = ["Hôte supplémentaire autorisé à recevoir le jeton (répétable)."],
            ["opt.mirror"] =
            [
                "URL de l'index miroir de même origine (répétable, uniquement à l'ajout d'une source).",
            ],
            ["opt.source-index"] = ["URL ou chemin local de l'index."],
            ["opt.config-key"] = ["Clé de configuration (rid)."],
            ["opt.config-value"] = ["Valeur ; vide supprime la clé."],
            ["opt.index-path"] =
            [
                "Répertoire d'index ou fichier sei-index.json (par défaut : le répertoire courant).",
            ],
            ["opt.check-artifacts"] =
            [
                "Télécharger les artefacts et vérifier la taille, le SHA-256 et sei.json.",
            ],
            ["opt.strict"] = ["Traiter les avertissements comme des erreurs."],
            ["opt.index-dir"] = ["Répertoire d'index (par défaut : le répertoire courant)."],
            ["opt.catalog-check"] =
            [
                "Comparer seulement ; sortir avec 1 si le catalogue manque ou est obsolète.",
            ],
            ["opt.shell"] = ["bash, zsh, fish ou powershell."],
            ["doctor.root-busy"] =
            [
                "la racine d'installation est utilisée par un autre processus ; relancez doctor une fois terminé",
            ],
            ["doctor.lock-missing"] = ["aucun verrou ; lancez `sk sync`"],
            ["doctor.lock-missing-entry"] = ["{0} est déclaré mais absent du verrou"],
            ["doctor.lock-direct"] = ["{0} est déclaré mais verrouillé comme transitif"],
            ["doctor.invalid-range"] = ["plage de versions '{0}' invalide pour {1}"],
            ["doctor.lock-version"] = ["{0} verrouille {1}, ce qui ne satisfait pas {2}"],
            ["doctor.lock-extra"] = ["{0} est direct dans le verrou mais non déclaré"],
            ["doctor.lock-target"] =
            [
                "le verrou cible la rid '{0}', mais la configuration sélectionne '{1}'",
            ],
            ["doctor.store-digest"] = ["l'empreinte de l'artefact de {0} est invalide"],
            ["doctor.store-busy"] =
            [
                "{0} {1} est mis à jour par un autre processus ; relancez doctor",
            ],
            ["doctor.store-missing"] = ["{0} {1} n'est pas dans le stockage"],
            ["doctor.store-manifest"] = ["le manifeste de {0} {1} ne correspond pas au verrou"],
            ["doctor.deploy-missing-state"] = ["l'état de déploiement manque ; lancez `sk sync`"],
            ["doctor.deploy-state-invalid"] = ["état de déploiement invalide"],
            ["doctor.deploy-state-schema"] =
            [
                "schemaVersion {0} de l'état de déploiement non pris en charge",
            ],
            ["doctor.deploy-state-files"] = ["état de déploiement invalide : files est null"],
            ["doctor.deploy-record"] = ["le fichier déployé {0} n'a pas d'enregistrement"],
            ["doctor.deploy-missing-file"] = ["le fichier déployé {0} manque"],
            ["doctor.deploy-hash"] = ["le fichier déployé {0} a changé"],
            ["doctor.transaction"] =
            [
                "une transaction de déploiement incomplète existe ; lancez `sk sync` pour l'annuler",
            ],
            ["doctor.backup"] =
            [
                "sauvegarde de déploiement résiduelle ; lancez `sk sync` ou supprimez-la",
            ],
            ["doctor.partial"] =
            [
                "{0} téléchargement partiel ; lancez `sk doctor --clean`",
                "{0} téléchargements partiels ; lancez `sk doctor --clean`",
            ],
            ["doctor.staging"] =
            [
                "{0} extraction interrompue ; lancez `sk doctor --clean`",
                "{0} extractions interrompues ; lancez `sk doctor --clean`",
            ],
            ["doctor.staging-in-use"] =
            [
                "une extraction interrompue est utilisée par un autre processus ; ignorée",
            ],
            ["doctor.partial-in-use"] =
            [
                "le téléchargement partiel {0} est utilisé par un autre processus ; ignoré",
            ],
            ["doctor.cleaned"] = ["{0} élément partiel nettoyé", "{0} éléments partiels nettoyés"],
        },
        ["ru"] = new(StringComparer.Ordinal)
        {
            ["cmd.tree"] = ["Show the dependency graph for a platform slice."],
            ["opt.list-installed"] = ["Only show the actually installed packages."],
            ["opt.list-locked"] = ["Only show locked packages."],
            ["opt.all-platforms"] = ["Query every platform covered by the lock."],
            ["opt.query-rid"] = ["Query one concrete platform RID."],
            ["opt.audit-installed"] = ["Audit the actually installed packages."],
            ["cmd.lock"] = ["Разрешить и поддерживать seiko.lock.json без развёртывания."],
            ["opt.rid"] = ["Конкретный целевой RID (можно повторять)."],
            ["opt.universal"] = ["Снять явное ограничение цели и разрешить все платформы."],
            ["opt.regenerate"] = ["Игнорировать существующий lock и ограничение покрытия и пересоздать."],
            ["opt.check"] = ["Проверить, что lock совпадает с полным новым разрешением, без записи."],
            ["opt.no-sync"] = ["Обновить объявления и lock без развёртывания и загрузки артефактов."],
            ["lock-up-to-date"] = ["lock актуален"],
            ["lock-unchanged"] = ["lock не изменился"],
            ["lock-done"] = ["seiko.lock.json обновлён"],
            ["help.examples"] = ["Примеры"],
            ["help.docs"] = ["Документация"],
            ["cmd.root"] = ["sk - универсальный менеджер пакетов Seiko (sk — сокращение от Seiko)"],
            ["cmd.init"] = ["Записать шаблон seiko.conf."],
            ["cmd.sync"] = ["Разрешить sei и развернуть файлы в корне установки."],
            ["cmd.add"] = ["Добавить прямую декларацию sei и синхронизировать."],
            ["cmd.remove"] = ["Удалить прямую декларацию sei и синхронизировать."],
            ["cmd.update"] = ["Обновить прямые декларации и синхронизировать."],
            ["cmd.list"] = ["Показать установленные sei из lock-файла."],
            ["cmd.rollback"] = ["Восстановить предыдущую генерацию."],
            ["cmd.generation"] = ["Просмотреть генерации развёртывания."],
            ["cmd.generation.list"] = ["Показать генерации, начиная с новейшей."],
            ["cmd.search"] = ["Искать имена, описания и теги sei в настроенных индексах."],
            ["cmd.info"] = ["Показать проект, версии, зависимости и число артефактов."],
            ["cmd.doctor"] =
            [
                "Проверить lock-файл, хранилище, развёртывание и незавершённые загрузки.",
            ],
            ["cmd.check"] =
            [
                "Проверить lock-файл, хранилище, развёртывание и незавершённые загрузки.",
            ],
            ["cmd.why"] = ["Объяснить, почему sei присутствует в графе зависимостей."],
            ["cmd.outdated"] = ["Показать sei, у которых есть более новые версии."],
            ["cmd.audit"] = ["Проверить установленные sei по уведомлениям и статусу вывода."],
            ["cmd.source"] = ["Управлять настроенными источниками."],
            ["cmd.source.list"] = ["Показать настроенные источники."],
            ["cmd.source.status"] = ["Проверить доступность, индекс и каталог источника."],
            ["cmd.source.add"] = ["Добавить источник."],
            ["cmd.source.remove"] = ["Удалить источник."],
            ["cmd.config"] = ["Читать или записывать конфигурацию корня установки."],
            ["cmd.config.get"] = ["Прочитать значение конфигурации."],
            ["cmd.config.set"] = ["Записать значение конфигурации."],
            ["cmd.cache"] = ["Просмотреть или очистить хранилище с адресацией по содержимому."],
            ["cmd.cache.status"] =
            [
                "Показать число артефактов и незавершённых загрузок в хранилище.",
            ],
            ["cmd.cache.verify"] = ["Проверить сохранённые артефакты."],
            ["cmd.cache.clean"] =
            [
                "Удалить артефакты, на которые не ссылается этот корень установки.",
            ],
            ["cmd.index"] = ["Просмотреть репозитории статических индексов."],
            ["cmd.index.verify"] = ["Проверить каталог индекса или файл sei-index.json."],
            ["cmd.index.catalog"] = ["Создать catalog.json или проверить его с --check."],
            ["cmd.completion"] = ["Вывести скрипт автодополнения оболочки."],
            ["cmd.help"] = ["Показать справку."],
            ["opt.json"] = ["Выводить машиночитаемый JSON."],
            ["opt.verbose"] = ["Показывать отладочные журналы и полные трассировки."],
            ["opt.quiet"] = ["Скрыть прогресс и вывод, кроме ошибок."],
            ["opt.offline"] =
            [
                "Использовать только данные из lock-файла, хранилища и кэша; не обращаться к сети.",
            ],
            ["opt.diagnostics"] = ["Показывать сведения об отношениях и ограничениях."],
            ["opt.color"] =
            [
                "Цвет вывода: auto (по умолчанию), always или never. NO_COLOR учитывается.",
            ],
            ["opt.root"] = ["Корень установки (по умолчанию — ближайший seiko.conf)."],
            ["opt.store"] = ["Каталог хранилища с адресацией по содержимому."],
            ["opt.proxy"] = ["URL HTTP-прокси; по умолчанию — системный прокси."],
            ["opt.jobs"] = ["Максимальное число одновременных HTTP-запросов (по умолчанию 4)."],
            ["opt.dry-run"] = ["Разрешить и показать план без загрузки и записи."],
            ["opt.adopt"] = ["Сохранить существующие файлы и записать их как принятые."],
            ["opt.force"] = ["Перезаписать или удалить конфликтующие существующие файлы."],
            ["opt.reset-preserved"] =
            [
                "Заменить файлы, объявленные preserve, копией из пакета и управлять ими дальше.",
            ],
            ["opt.pre"] = ["Разрешить предварительные версии."],
            ["opt.frozen"] = ["Повторить seiko.lock.json без разрешения."],
            ["opt.locked"] = ["Завершиться ошибкой, если lock-файл устарел."],
            ["opt.latest-installable"] =
            [
                "Выбрать наибольшую версию с артефактом для разрешённого графа.",
            ],
            ["opt.allow-critical"] = ["Разрешить версии с критическим уведомлением."],
            ["opt.latest"] = ["Переписать прямые диапазоны на последнюю версию."],
            ["opt.remove-names"] = ["Прямые декларации, удаляемые в той же операции."],
            ["opt.purge"] = ["Также удалить config/seiko/<name>.conf и data/seiko/<name>/."],
            ["opt.to"] = ["Номер генерации для отката."],
            ["opt.rollback-dry-run"] = ["Показать различия с целевой генерацией, ничего не меняя."],
            ["opt.allow-rid-change"] =
            [
                "Разрешить откат к генерации, развёрнутой для другого RID.",
            ],
            ["opt.search-terms"] = ["Фрагменты имени, описания или тега для поиска."],
            ["opt.tag"] = ["Только sei с этим точным тегом."],
            ["opt.license"] = ["Только sei с этой точной лицензией SPDX."],
            ["opt.limit"] = ["Максимальное число результатов."],
            ["opt.versions"] = ["Показать все версии, а не только заметные."],
            ["opt.sei-name"] = ["Имя sei."],
            ["opt.direct-name"] = ["Имя прямого sei."],
            ["opt.update-name"] = ["Имя прямого sei; если не указано — все прямые декларации."],
            ["opt.add-names"] = ["Одно или несколько имён sei с необязательным @range."],
            ["opt.clean"] = ["Удалить все незавершённые загрузки."],
            ["opt.security-only"] = ["Сообщать только об уведомлениях, без снятия и устаревания."],
            ["opt.fail-on"] =
            [
                "Завершиться с кодом 1 при этой серьёзности или выше: low, moderate, high, critical.",
            ],
            ["opt.source-id"] = ["Идентификатор источника."],
            ["opt.source-status-id"] = ["Идентификатор источника (по умолчанию — все источники)."],
            ["opt.allow-host"] =
            [
                "Дополнительный хост, которому разрешено получать токен (можно повторять).",
            ],
            ["opt.mirror"] =
            [
                "URL зеркального индекса того же источника (можно повторять, только при добавлении источника).",
            ],
            ["opt.source-index"] = ["URL или локальный путь индекса."],
            ["opt.config-key"] = ["Ключ конфигурации (rid)."],
            ["opt.config-value"] = ["Значение; пустое удаляет ключ."],
            ["opt.index-path"] =
            [
                "Каталог индекса или файл sei-index.json (по умолчанию — текущий каталог).",
            ],
            ["opt.check-artifacts"] =
            [
                "Загрузить артефакты и проверить размер, SHA-256 и sei.json.",
            ],
            ["opt.strict"] = ["Считать предупреждения ошибками."],
            ["opt.index-dir"] = ["Каталог индекса (по умолчанию — текущий каталог)."],
            ["opt.catalog-check"] =
            [
                "Только сравнить; код 1, если каталог отсутствует или устарел.",
            ],
            ["opt.shell"] = ["bash, zsh, fish или powershell."],
            ["doctor.root-busy"] =
            [
                "корень установки занят другим процессом; повторите doctor после его завершения",
            ],
            ["doctor.lock-missing"] = ["нет lock-файла; запустите `sk sync`"],
            ["doctor.lock-missing-entry"] = ["{0} объявлен, но отсутствует в lock-файле"],
            ["doctor.lock-direct"] = ["{0} объявлен, но закреплён как транзитивный"],
            ["doctor.invalid-range"] = ["недопустимый диапазон версий '{0}' для {1}"],
            ["doctor.lock-version"] = ["{0} закрепляет {1}, что не удовлетворяет {2}"],
            ["doctor.lock-extra"] = ["{0} является прямым в lock-файле, но не объявлен"],
            ["doctor.lock-target"] =
            [
                "lock-файл нацелен на rid '{0}', но конфигурация выбирает '{1}'",
            ],
            ["doctor.store-digest"] = ["у {0} недопустимый дайджест артефакта"],
            ["doctor.store-busy"] = ["{0} {1} обновляется другим процессом; повторите doctor"],
            ["doctor.store-missing"] = ["{0} {1} отсутствует в хранилище"],
            ["doctor.store-manifest"] = ["манифест {0} {1} не соответствует lock-файлу"],
            ["doctor.deploy-missing-state"] =
            [
                "состояние развёртывания отсутствует; запустите `sk sync`",
            ],
            ["doctor.deploy-state-invalid"] = ["недопустимое состояние развёртывания"],
            ["doctor.deploy-state-schema"] =
            [
                "неподдерживаемая schemaVersion {0} состояния развёртывания",
            ],
            ["doctor.deploy-state-files"] =
            [
                "недопустимое состояние развёртывания: files равен null",
            ],
            ["doctor.deploy-record"] = ["у развёрнутого файла {0} нет записи"],
            ["doctor.deploy-missing-file"] = ["развёрнутый файл {0} отсутствует"],
            ["doctor.deploy-hash"] = ["развёрнутый файл {0} изменён"],
            ["doctor.transaction"] =
            [
                "есть незавершённая транзакция развёртывания; запустите `sk sync` для отката",
            ],
            ["doctor.backup"] =
            [
                "осталась резервная копия развёртывания; запустите `sk sync` или удалите её",
            ],
            ["doctor.partial"] =
            [
                "{0} незавершённая загрузка; запустите `sk doctor --clean`",
                "{0} незавершённые загрузки; запустите `sk doctor --clean`",
                "{0} незавершённых загрузок; запустите `sk doctor --clean`",
                "{0} незавершённых загрузок; запустите `sk doctor --clean`",
            ],
            ["doctor.staging"] =
            [
                "{0} прерванное извлечение; запустите `sk doctor --clean`",
                "{0} прерванных извлечения; запустите `sk doctor --clean`",
                "{0} прерванных извлечений; запустите `sk doctor --clean`",
                "{0} прерванных извлечений; запустите `sk doctor --clean`",
            ],
            ["doctor.staging-in-use"] =
            [
                "прерванное извлечение используется другим процессом; пропущено",
            ],
            ["doctor.partial-in-use"] =
            [
                "незавершённая загрузка {0} используется другим процессом; пропущена",
            ],
            ["doctor.cleaned"] =
            [
                "очищен {0} частичный элемент",
                "очищено {0} частичных элемента",
                "очищено {0} частичных элементов",
                "очищено {0} частичных элементов",
            ],
        },
        ["es"] = new(StringComparer.Ordinal)
        {
            ["cmd.tree"] = ["Show the dependency graph for a platform slice."],
            ["opt.list-installed"] = ["Only show the actually installed packages."],
            ["opt.list-locked"] = ["Only show locked packages."],
            ["opt.all-platforms"] = ["Query every platform covered by the lock."],
            ["opt.query-rid"] = ["Query one concrete platform RID."],
            ["opt.audit-installed"] = ["Audit the actually installed packages."],
            ["cmd.lock"] = ["Resolver y mantener seiko.lock.json sin desplegar."],
            ["opt.rid"] = ["RID objetivo concreto (repetible)."],
            ["opt.universal"] = ["Quitar la restricción explícita de objetivo y resolver todas las plataformas."],
            ["opt.regenerate"] = ["Ignorar el bloqueo existente y la restricción de cobertura y regenerar."],
            ["opt.check"] = ["Verificar que el bloqueo coincide con una nueva resolución completa sin escribir."],
            ["opt.no-sync"] = ["Actualizar declaraciones y bloqueo sin desplegar ni descargar artefactos."],
            ["lock-up-to-date"] = ["el bloqueo está al día"],
            ["lock-unchanged"] = ["el bloqueo no ha cambiado"],
            ["lock-done"] = ["seiko.lock.json actualizado"],
            ["help.examples"] = ["Ejemplos"],
            ["help.docs"] = ["Documentación"],
            ["cmd.root"] =
            [
                "sk - gestor de paquetes general de Seiko (sk es la abreviatura de Seiko)",
            ],
            ["cmd.init"] = ["Escribir una plantilla de seiko.conf."],
            ["cmd.sync"] = ["Resolver sei y desplegar archivos en la raíz de instalación."],
            ["cmd.add"] = ["Añadir una declaración sei directa y sincronizar."],
            ["cmd.remove"] = ["Quitar una declaración sei directa y sincronizar."],
            ["cmd.update"] = ["Actualizar las declaraciones directas y sincronizar."],
            ["cmd.list"] = ["Listar los sei instalados según el bloqueo."],
            ["cmd.rollback"] = ["Restaurar una generación anterior."],
            ["cmd.generation"] = ["Inspeccionar las generaciones de despliegue."],
            ["cmd.generation.list"] =
            [
                "Listar las generaciones, de la más reciente a la más antigua.",
            ],
            ["cmd.search"] =
            [
                "Buscar nombres, descripciones y etiquetas de sei en los índices configurados.",
            ],
            ["cmd.info"] =
            [
                "Mostrar el proyecto, las versiones, las dependencias y el número de artefactos.",
            ],
            ["cmd.doctor"] =
            [
                "Comprobar el bloqueo, el almacén, el despliegue y las descargas parciales.",
            ],
            ["cmd.check"] =
            [
                "Comprobar el bloqueo, el almacén, el despliegue y las descargas parciales.",
            ],
            ["cmd.why"] = ["Explicar por qué un sei está en el grafo de dependencias."],
            ["cmd.outdated"] = ["Informar de los sei que tienen versiones más recientes."],
            ["cmd.audit"] = ["Comprobar los sei instalados frente a avisos y retiradas."],
            ["cmd.source"] = ["Gestionar las fuentes configuradas."],
            ["cmd.source.list"] = ["Listar las fuentes configuradas."],
            ["cmd.source.status"] =
            [
                "Comprobar la accesibilidad, el índice y el catálogo de una fuente.",
            ],
            ["cmd.source.add"] = ["Añadir una fuente."],
            ["cmd.source.remove"] = ["Quitar una fuente."],
            ["cmd.config"] = ["Leer o escribir la configuración de la raíz de instalación."],
            ["cmd.config.get"] = ["Leer un valor de configuración."],
            ["cmd.config.set"] = ["Escribir un valor de configuración."],
            ["cmd.cache"] = ["Inspeccionar o limpiar el almacén direccionado por contenido."],
            ["cmd.cache.status"] =
            [
                "Mostrar el número de artefactos y descargas parciales del almacén.",
            ],
            ["cmd.cache.verify"] = ["Verificar los artefactos almacenados."],
            ["cmd.cache.clean"] =
            [
                "Eliminar los artefactos no referenciados por esta raíz de instalación.",
            ],
            ["cmd.index"] = ["Inspeccionar repositorios de índices estáticos."],
            ["cmd.index.verify"] = ["Validar un directorio de índice o un archivo sei-index.json."],
            ["cmd.index.catalog"] = ["Generar catalog.json o comprobarlo con --check."],
            ["cmd.completion"] = ["Imprimir un script de autocompletado de shell."],
            ["cmd.help"] = ["Mostrar la ayuda."],
            ["opt.json"] = ["Emitir JSON legible por máquina."],
            ["opt.verbose"] = ["Mostrar registros de depuración y trazas completas."],
            ["opt.quiet"] = ["Suprimir el progreso y la salida que no sea de error."],
            ["opt.offline"] =
            [
                "Usar solo metadatos bloqueados, almacenados y en caché; no acceder a la red.",
            ],
            ["opt.diagnostics"] = ["Mostrar detalles de relaciones y restricciones."],
            ["opt.color"] =
            [
                "Color de salida: auto (predeterminado), always o never. Se respeta NO_COLOR.",
            ],
            ["opt.root"] = ["Raíz de instalación (por defecto, el seiko.conf más cercano)."],
            ["opt.store"] = ["Directorio del almacén direccionado por contenido."],
            ["opt.proxy"] = ["URL del proxy HTTP; por defecto, el proxy del sistema."],
            ["opt.jobs"] = ["Número máximo de solicitudes HTTP simultáneas (4 por defecto)."],
            ["opt.dry-run"] = ["Resolver e imprimir el plan sin descargar ni escribir."],
            ["opt.adopt"] = ["Conservar los archivos existentes y registrarlos como adoptados."],
            ["opt.force"] = ["Sobrescribir o eliminar los archivos existentes en conflicto."],
            ["opt.reset-preserved"] =
            [
                "Reemplazar por la copia del paquete los archivos declarados preserve y gestionarlos desde ahora.",
            ],
            ["opt.pre"] = ["Permitir versiones preliminares."],
            ["opt.frozen"] = ["Reproducir seiko.lock.json sin resolver."],
            ["opt.locked"] = ["Fallar si el bloqueo está desactualizado."],
            ["opt.latest-installable"] =
            [
                "Elegir la versión más alta con un artefacto para el grafo resuelto.",
            ],
            ["opt.allow-critical"] = ["Permitir resolver versiones con un aviso crítico."],
            ["opt.latest"] = ["Reescribir los rangos directos a la última versión."],
            ["opt.remove-names"] =
            [
                "Declaraciones directas que se quitarán en la misma operación.",
            ],
            ["opt.purge"] = ["Eliminar también config/seiko/<name>.conf y data/seiko/<name>/."],
            ["opt.to"] = ["Número de generación al que volver."],
            ["opt.rollback-dry-run"] =
            [
                "Mostrar las diferencias con la generación de destino sin cambiar nada.",
            ],
            ["opt.allow-rid-change"] =
            [
                "Permitir volver a una generación desplegada para otro RID.",
            ],
            ["opt.search-terms"] = ["Fragmentos de nombre, descripción o etiqueta que buscar."],
            ["opt.tag"] = ["Solo sei con esta etiqueta exacta."],
            ["opt.license"] = ["Solo sei con esta licencia SPDX exacta."],
            ["opt.limit"] = ["Número máximo de resultados."],
            ["opt.versions"] = ["Mostrar todas las versiones, no solo las destacadas."],
            ["opt.sei-name"] = ["Nombre del sei."],
            ["opt.direct-name"] = ["Nombre del sei directo."],
            ["opt.update-name"] =
            [
                "Nombre del sei directo; todas las declaraciones directas si se omite.",
            ],
            ["opt.add-names"] = ["Uno o más nombres de sei con un rango @ opcional."],
            ["opt.clean"] = ["Eliminar todas las descargas parciales."],
            ["opt.security-only"] =
            [
                "Informar solo de avisos, no de retiradas ni desaprobaciones.",
            ],
            ["opt.fail-on"] =
            [
                "Salir con 1 en esta gravedad o peor: low, moderate, high, critical.",
            ],
            ["opt.source-id"] = ["Identificador de la fuente."],
            ["opt.source-status-id"] = ["ID de la fuente (por defecto, todas las fuentes)."],
            ["opt.allow-host"] = ["Host adicional autorizado a recibir el token (repetible)."],
            ["opt.mirror"] =
            [
                "URL del índice espejo del mismo origen (repetible, solo al añadir una fuente).",
            ],
            ["opt.source-index"] = ["URL o ruta local del índice."],
            ["opt.config-key"] = ["Clave de configuración (rid)."],
            ["opt.config-value"] = ["Valor; vacío elimina la clave."],
            ["opt.index-path"] =
            [
                "Directorio de índice o archivo sei-index.json (por defecto, el directorio actual).",
            ],
            ["opt.check-artifacts"] =
            [
                "Descargar artefactos y verificar tamaño, SHA-256 y sei.json.",
            ],
            ["opt.strict"] = ["Tratar los avisos como errores."],
            ["opt.index-dir"] = ["Directorio de índice (por defecto, el directorio actual)."],
            ["opt.catalog-check"] =
            [
                "Solo comparar; salir con 1 si falta el catálogo o está desactualizado.",
            ],
            ["opt.shell"] = ["bash, zsh, fish o powershell."],
            ["doctor.root-busy"] =
            [
                "la raíz de instalación está en uso por otro proceso; vuelva a ejecutar doctor cuando termine",
            ],
            ["doctor.lock-missing"] = ["no hay bloqueo; ejecute `sk sync`"],
            ["doctor.lock-missing-entry"] = ["{0} está declarado pero no está en el bloqueo"],
            ["doctor.lock-direct"] = ["{0} está declarado pero bloqueado como transitivo"],
            ["doctor.invalid-range"] = ["rango de versiones '{0}' no válido para {1}"],
            ["doctor.lock-version"] = ["{0} bloquea {1}, que no satisface {2}"],
            ["doctor.lock-extra"] = ["{0} es directo en el bloqueo pero no está declarado"],
            ["doctor.lock-target"] =
            [
                "el bloqueo apunta a rid '{0}', pero la configuración selecciona '{1}'",
            ],
            ["doctor.store-digest"] = ["{0} tiene un resumen de artefacto no válido"],
            ["doctor.store-busy"] =
            [
                "otro proceso está actualizando {0} {1}; vuelva a ejecutar doctor",
            ],
            ["doctor.store-missing"] = ["{0} {1} no está en el almacén"],
            ["doctor.store-manifest"] = ["el manifiesto de {0} {1} no coincide con el bloqueo"],
            ["doctor.deploy-missing-state"] = ["falta el estado de despliegue; ejecute `sk sync`"],
            ["doctor.deploy-state-invalid"] = ["estado de despliegue no válido"],
            ["doctor.deploy-state-schema"] =
            [
                "schemaVersion {0} del estado de despliegue no admitida",
            ],
            ["doctor.deploy-state-files"] = ["estado de despliegue no válido: files es null"],
            ["doctor.deploy-record"] = ["el archivo desplegado {0} no tiene registro"],
            ["doctor.deploy-missing-file"] = ["falta el archivo desplegado {0}"],
            ["doctor.deploy-hash"] = ["el archivo desplegado {0} ha cambiado"],
            ["doctor.transaction"] =
            [
                "existe una transacción de despliegue incompleta; ejecute `sk sync` para revertirla",
            ],
            ["doctor.backup"] =
            [
                "copia de seguridad de despliegue sobrante; ejecute `sk sync` o elimínela",
            ],
            ["doctor.partial"] =
            [
                "{0} descarga parcial; ejecute `sk doctor --clean`",
                "{0} descargas parciales; ejecute `sk doctor --clean`",
            ],
            ["doctor.staging"] =
            [
                "{0} extracción interrumpida; ejecute `sk doctor --clean`",
                "{0} extracciones interrumpidas; ejecute `sk doctor --clean`",
            ],
            ["doctor.staging-in-use"] =
            [
                "una extracción interrumpida está en uso por otro proceso; omitida",
            ],
            ["doctor.partial-in-use"] =
            [
                "la descarga parcial {0} está en uso por otro proceso; omitida",
            ],
            ["doctor.cleaned"] =
            [
                "{0} elemento parcial limpiado",
                "{0} elementos parciales limpiados",
            ],
        },
        ["ar"] = new(StringComparer.Ordinal)
        {
            ["cmd.tree"] = ["Show the dependency graph for a platform slice."],
            ["opt.list-installed"] = ["Only show the actually installed packages."],
            ["opt.list-locked"] = ["Only show locked packages."],
            ["opt.all-platforms"] = ["Query every platform covered by the lock."],
            ["opt.query-rid"] = ["Query one concrete platform RID."],
            ["opt.audit-installed"] = ["Audit the actually installed packages."],
            ["cmd.lock"] = ["حل seiko.lock.json وصيانته دون نشر."],
            ["opt.rid"] = ["معرّف RID هدف محدد (قابل للتكرار)."],
            ["opt.universal"] = ["إزالة قيد الهدف الصريح وحل جميع المنصات."],
            ["opt.regenerate"] = ["تجاهل القفل الحالي وقيد التغطية وإعادة التوليد."],
            ["opt.check"] = ["التحقق من مطابقة القفل لحل كامل جديد دون كتابة."],
            ["opt.no-sync"] = ["تحديث التصريحات والقفل دون نشر أو تنزيل القطع."],
            ["lock-up-to-date"] = ["القفل محدّث"],
            ["lock-unchanged"] = ["لم يتغير القفل"],
            ["lock-done"] = ["تم تحديث seiko.lock.json"],
            ["help.examples"] = ["أمثلة"],
            ["help.docs"] = ["التوثيق"],
            ["cmd.root"] = ["sk - مدير حزم Seiko العام (sk اختصار لـ Seiko)"],
            ["cmd.init"] = ["كتابة قالب seiko.conf."],
            ["cmd.sync"] = ["حل sei ونشر الملفات إلى جذر التثبيت."],
            ["cmd.add"] = ["إضافة إعلان sei مباشر ومزامنته."],
            ["cmd.remove"] = ["إزالة إعلان sei مباشر ومزامنته."],
            ["cmd.update"] = ["تحديث الإعلانات المباشرة ومزامنتها."],
            ["cmd.list"] = ["سرد sei المثبتة من القفل."],
            ["cmd.rollback"] = ["استعادة جيل نشر سابق."],
            ["cmd.generation"] = ["فحص أجيال النشر."],
            ["cmd.generation.list"] = ["سرد الأجيال من الأحدث إلى الأقدم."],
            ["cmd.search"] = ["البحث عن أسماء sei وأوصافها ووسومها في الفهارس المكوّنة."],
            ["cmd.info"] = ["عرض المشروع والإصدارات والاعتماديات وأعداد القطع."],
            ["cmd.doctor"] = ["فحص القفل والمخزن والنشر والتنزيلات غير المكتملة."],
            ["cmd.check"] = ["فحص القفل والمخزن والنشر والتنزيلات غير المكتملة."],
            ["cmd.why"] = ["شرح سبب وجود sei في رسم الاعتماديات."],
            ["cmd.outdated"] = ["الإبلاغ عن sei التي لها إصدارات أحدث."],
            ["cmd.audit"] = ["فحص sei المثبتة مقابل التنبيهات وحالات السحب."],
            ["cmd.source"] = ["إدارة المصادر المكوّنة."],
            ["cmd.source.list"] = ["سرد المصادر المكوّنة."],
            ["cmd.source.status"] = ["فحص إمكانية الوصول إلى المصدر وفهرسه وكتالوجه."],
            ["cmd.source.add"] = ["إضافة مصدر."],
            ["cmd.source.remove"] = ["إزالة مصدر."],
            ["cmd.config"] = ["قراءة أو كتابة إعداد جذر التثبيت."],
            ["cmd.config.get"] = ["قراءة قيمة إعداد."],
            ["cmd.config.set"] = ["كتابة قيمة إعداد."],
            ["cmd.cache"] = ["فحص أو تنظيف المخزن المعنون بالمحتوى."],
            ["cmd.cache.status"] = ["عرض أعداد القطع والتنزيلات غير المكتملة في المخزن."],
            ["cmd.cache.verify"] = ["التحقق من القطع المخزنة."],
            ["cmd.cache.clean"] = ["حذف القطع غير المشار إليها من جذر التثبيت هذا."],
            ["cmd.index"] = ["فحص مستودعات الفهارس الثابتة."],
            ["cmd.index.verify"] = ["التحقق من دليل فهرس أو ملف sei-index.json."],
            ["cmd.index.catalog"] = ["إنشاء catalog.json أو فحصه باستخدام --check."],
            ["cmd.completion"] = ["طباعة سكربت إكمال الصدفة."],
            ["cmd.help"] = ["عرض المساعدة."],
            ["opt.json"] = ["إخراج JSON قابل للقراءة آليًا."],
            ["opt.verbose"] = ["عرض سجلات التصحيح والتتبعات الكاملة."],
            ["opt.quiet"] = ["كتم التقدم والمخرجات غير المتعلقة بالأخطاء."],
            ["opt.offline"] =
            [
                "استخدام البيانات المقفلة والمخزنة والمخزنة مؤقتًا فقط؛ دون الوصول إلى الشبكة.",
            ],
            ["opt.diagnostics"] = ["عرض تفاصيل العلاقات والقيود."],
            ["opt.color"] = ["لون المخرجات: auto (افتراضي) أو always أو never. يُحترم NO_COLOR."],
            ["opt.root"] = ["جذر التثبيت (افتراضيًا أقرب seiko.conf)."],
            ["opt.store"] = ["دليل المخزن المعنون بالمحتوى."],
            ["opt.proxy"] = ["عنوان وكيل HTTP؛ افتراضيًا وكيل النظام."],
            ["opt.jobs"] = ["أقصى عدد لطلبات HTTP المتزامنة (4 افتراضيًا)."],
            ["opt.dry-run"] = ["حل الخطة وطباعتها دون تنزيل أو كتابة."],
            ["opt.adopt"] = ["الاحتفاظ بالملفات الموجودة وتسجيلها كمتبنّاة."],
            ["opt.force"] = ["استبدال أو حذف الملفات الموجودة المتعارضة."],
            ["opt.reset-preserved"] =
            [
                "استبدال الملفات المعلنة preserve بنسخة الحزمة وإدارتها من الآن.",
            ],
            ["opt.pre"] = ["السماح بالإصدارات المسبقة."],
            ["opt.frozen"] = ["إعادة تشغيل seiko.lock.json دون حل."],
            ["opt.locked"] = ["الفشل إذا كان القفل قديمًا."],
            ["opt.latest-installable"] = ["اختيار أعلى إصدار له قطعة للرسم المحلول."],
            ["opt.allow-critical"] = ["السماح بحل إصدارات ذات تنبيه حرج."],
            ["opt.latest"] = ["إعادة كتابة النطاقات المباشرة إلى أحدث إصدار."],
            ["opt.remove-names"] = ["الإعلانات المباشرة التي ستُزال في العملية نفسها."],
            ["opt.purge"] = ["حذف config/seiko/<name>.conf وdata/seiko/<name>/ أيضًا."],
            ["opt.to"] = ["رقم الجيل المطلوب الرجوع إليه."],
            ["opt.rollback-dry-run"] = ["عرض الفروق مع الجيل الهدف دون تغيير أي شيء."],
            ["opt.allow-rid-change"] = ["السماح بالرجوع إلى جيل نُشر لـ RID مختلف."],
            ["opt.search-terms"] = ["أجزاء من الاسم أو الوصف أو الوسم للبحث عنها."],
            ["opt.tag"] = ["sei ذات هذا الوسم فقط."],
            ["opt.license"] = ["sei ذات رخصة SPDX هذه فقط."],
            ["opt.limit"] = ["أقصى عدد للنتائج."],
            ["opt.versions"] = ["عرض كل الإصدارات، لا البارزة فقط."],
            ["opt.sei-name"] = ["اسم sei."],
            ["opt.direct-name"] = ["اسم sei المباشر."],
            ["opt.update-name"] = ["اسم sei المباشر؛ كل الإعلانات المباشرة عند الإغفال."],
            ["opt.add-names"] = ["اسم sei واحد أو أكثر مع نطاق @ اختياري."],
            ["opt.clean"] = ["حذف كل التنزيلات غير المكتملة."],
            ["opt.security-only"] = ["الإبلاغ عن التنبيهات فقط، دون السحب أو الإهمال."],
            ["opt.fail-on"] =
            [
                "الخروج بالرمز 1 عند هذه الخطورة أو أعلى: low أو moderate أو high أو critical.",
            ],
            ["opt.source-id"] = ["معرّف المصدر."],
            ["opt.source-status-id"] = ["معرّف المصدر (افتراضيًا كل المصادر)."],
            ["opt.allow-host"] = ["مضيف إضافي مسموح له باستلام الرمز (قابل للتكرار)."],
            ["opt.mirror"] = ["عنوان فهرس المرآة لنفس المصدر (قابل للتكرار، فقط عند إضافة مصدر)."],
            ["opt.source-index"] = ["عنوان الفهرس أو مساره المحلي."],
            ["opt.config-key"] = ["مفتاح الإعداد (rid)."],
            ["opt.config-value"] = ["القيمة؛ فارغة تحذف المفتاح."],
            ["opt.index-path"] = ["دليل الفهرس أو ملف sei-index.json (افتراضيًا الدليل الحالي)."],
            ["opt.check-artifacts"] = ["تنزيل القطع والتحقق من الحجم وSHA-256 وsei.json."],
            ["opt.strict"] = ["اعتبار التحذيرات أخطاء."],
            ["opt.index-dir"] = ["دليل الفهرس (افتراضيًا الدليل الحالي)."],
            ["opt.catalog-check"] =
            [
                "المقارنة فقط؛ الخروج بالرمز 1 إذا كان الفهرس مفقودًا أو قديمًا.",
            ],
            ["opt.shell"] = ["bash أو zsh أو fish أو powershell."],
            ["doctor.root-busy"] =
            [
                "جذر التثبيت قيد الاستخدام بواسطة عملية أخرى؛ أعد تشغيل doctor بعد انتهائها",
            ],
            ["doctor.lock-missing"] = ["لا يوجد قفل؛ شغّل `sk sync`"],
            ["doctor.lock-missing-entry"] = ["{0} معلن لكنه ليس في القفل"],
            ["doctor.lock-direct"] = ["{0} معلن لكنه مقفل كاعتماد غير مباشر"],
            ["doctor.invalid-range"] = ["نطاق الإصدارات '{0}' غير صالح لـ {1}"],
            ["doctor.lock-version"] = ["{0} يقفل {1}، وهو لا يلبي {2}"],
            ["doctor.lock-extra"] = ["{0} مباشر في القفل لكنه غير معلن"],
            ["doctor.lock-target"] = ["القفل يستهدف rid '{0}'، لكن الإعداد يختار '{1}'"],
            ["doctor.store-digest"] = ["بصمة قطعة {0} غير صالحة"],
            ["doctor.store-busy"] = ["{0} {1} قيد التحديث بواسطة عملية أخرى؛ أعد تشغيل doctor"],
            ["doctor.store-missing"] = ["{0} {1} غير موجود في المخزن"],
            ["doctor.store-manifest"] = ["بيان {0} {1} لا يطابق القفل"],
            ["doctor.deploy-missing-state"] = ["حالة النشر مفقودة؛ شغّل `sk sync`"],
            ["doctor.deploy-state-invalid"] = ["حالة نشر غير صالحة"],
            ["doctor.deploy-state-schema"] = ["schemaVersion {0} لحالة النشر غير مدعومة"],
            ["doctor.deploy-state-files"] = ["حالة نشر غير صالحة: files فارغ"],
            ["doctor.deploy-record"] = ["الملف المنشور {0} ليس له سجل"],
            ["doctor.deploy-missing-file"] = ["الملف المنشور {0} مفقود"],
            ["doctor.deploy-hash"] = ["الملف المنشور {0} تغيّر"],
            ["doctor.transaction"] = ["توجد معاملة نشر غير مكتملة؛ شغّل `sk sync` للتراجع عنها"],
            ["doctor.backup"] = ["نسخة احتياطية متبقية من النشر؛ شغّل `sk sync` أو احذفها"],
            ["doctor.partial"] =
            [
                "{0} تنزيل جزئي؛ شغّل `sk doctor --clean`",
                "{0} تنزيل جزئي؛ شغّل `sk doctor --clean`",
                "{0} تنزيلان جزئيان؛ شغّل `sk doctor --clean`",
                "{0} تنزيلات جزئية؛ شغّل `sk doctor --clean`",
                "{0} تنزيلًا جزئيًا؛ شغّل `sk doctor --clean`",
                "{0} تنزيلًا جزئيًا؛ شغّل `sk doctor --clean`",
            ],
            ["doctor.staging"] =
            [
                "{0} استخراج متوقف؛ شغّل `sk doctor --clean`",
                "{0} استخراج متوقف؛ شغّل `sk doctor --clean`",
                "{0} استخراجان متوقفان؛ شغّل `sk doctor --clean`",
                "{0} عمليات استخراج متوقفة؛ شغّل `sk doctor --clean`",
                "{0} عملية استخراج متوقفة؛ شغّل `sk doctor --clean`",
                "{0} عملية استخراج متوقفة؛ شغّل `sk doctor --clean`",
            ],
            ["doctor.staging-in-use"] = ["استخراج متوقف قيد الاستخدام بواسطة عملية أخرى؛ تم تخطيه"],
            ["doctor.partial-in-use"] =
            [
                "التنزيل الجزئي {0} قيد الاستخدام بواسطة عملية أخرى؛ تم تخطيه",
            ],
            ["doctor.cleaned"] =
            [
                "تم تنظيف {0} عنصر جزئي",
                "تم تنظيف {0} عنصر جزئي",
                "تم تنظيف {0} عنصرين جزئيين",
                "تم تنظيف {0} عناصر جزئية",
                "تم تنظيف {0} عنصرًا جزئيًا",
                "تم تنظيف {0} عنصرًا جزئيًا",
            ],
        },
    };
}
