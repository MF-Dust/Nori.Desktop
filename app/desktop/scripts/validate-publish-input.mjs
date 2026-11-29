import { SUPPORTED_RIDS, numericVersionFromProduct, validateProductVersion, validateRevision } from "./version-validation.mjs";

const [version, revision, ...rids] = process.argv.slice(2);
validateProductVersion(version);
numericVersionFromProduct(version);
validateRevision(revision);
for (const rid of rids) if (!SUPPORTED_RIDS.includes(rid)) throw new Error(`RID 无效: ${rid}`);
