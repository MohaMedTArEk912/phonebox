"""Classpath for JVM checks that use the Android build's cached Kotlin compiler."""

import os
from pathlib import Path
import re
import xml.etree.ElementTree as ET


def cached_kotlin_classpaths(root):
    build = (root / "android/build.gradle.kts").read_text(encoding="utf-8")
    version = re.search(r'kotlin.android"\) version "([^"]+)"', build)[1]
    cache = Path(os.environ.get("GRADLE_USER_HOME", Path.home() / ".gradle")) / "caches/modules-2/files-2.1"

    def artifact(group, name, ver, ext="jar"):
        matches = list((cache / group / name / ver).glob(f"*/{name}-{ver}.{ext}"))
        if not matches:
            raise SystemExit(f"Missing cached {group}:{name}:{ver}; run the Android Gradle build first")
        return matches[0]

    namespace = {"m": "http://maven.apache.org/POM/4.0.0"}
    compiler = artifact("org.jetbrains.kotlin", "kotlin-compiler-embeddable", version)
    pom = ET.parse(artifact("org.jetbrains.kotlin", "kotlin-compiler-embeddable", version, "pom"))
    dependencies = [artifact(*(dep.findtext("m:" + key, namespaces=namespace) for key in ("groupId", "artifactId", "version")))
                    for dep in pom.findall("m:dependencies/m:dependency", namespace)]
    stdlib = artifact("org.jetbrains.kotlin", "kotlin-stdlib", version)
    # Source and documentation JARs can be cached beside the runtime JAR.
    annotation_root = cache / "org.jetbrains/annotations"
    annotations = sorted(path for path in annotation_root.glob("*/*/annotations-*.jar")
                         if path.name == f"annotations-{path.parent.parent.name}.jar")
    if not annotations:
        raise SystemExit("Missing cached JetBrains annotations; run the Android Gradle build first")
    return (os.pathsep.join(map(str, [compiler, *dependencies, annotations[-1]])),
            os.pathsep.join(map(str, [stdlib, annotations[-1]])))
