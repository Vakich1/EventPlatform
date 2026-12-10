from pathlib import Path
import sys
import xml.etree.ElementTree as ET


def main():
    results = Path(sys.argv[1])
    # VSTest also copies collector attachments under the TRX logger's In directory.
    reports = list(results.glob("*/coverage.cobertura.xml"))
    if len(reports) != 1:
        print(f"Expected one Cobertura report in {results}, found {len(reports)}.", file=sys.stderr)
        return 1

    report = ET.parse(reports[0]).getroot()
    packages = {
        package.attrib["name"]: package
        for package in report.findall("./packages/package")
    }
    expected = {"EventPlatform.Application", "EventPlatform.Domain"}
    if missing := expected - packages.keys():
        print(f"Coverage report is missing: {', '.join(sorted(missing))}.", file=sys.stderr)
        return 1

    for name in sorted(expected):
        package = packages[name]
        classes = package.findall("./classes/class/lines/line")
        covered = sum(int(line.attrib["hits"]) > 0 for line in classes)
        print(f"{name}: {float(package.attrib['line-rate']):.2%} line coverage ({covered}/{len(classes)} class lines)")

    covered = int(report.attrib["lines-covered"])
    total = int(report.attrib["lines-valid"])
    if total == 0:
        print("Coverage report contains no executable lines.", file=sys.stderr)
        return 1
    print(f"Combined unit test line coverage: {covered}/{total} ({covered / total:.2%})")
    print(f"Report: {reports[0]}")
    if covered * 100 < total * 85:
        print("Coverage is below the required 85%.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
