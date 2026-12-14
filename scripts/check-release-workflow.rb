#!/usr/bin/env ruby
require "yaml"

path = File.expand_path("../.github/workflows/release.yml", __dir__)
workflow = YAML.safe_load(File.read(path), aliases: true)
jobs = workflow.fetch("jobs")
jobs.each do |name, job|
  [job, *job.fetch("steps", [])].each do |entry|
    ref = entry["uses"]
    next unless ref
    next if ref.start_with?("./") || ref.match?(/\A[^@\s]+@[0-9a-f]{40}\z/)

    abort "#{name}: pin #{ref} to a full upstream commit"
  end
end

input = workflow.fetch("on").fetch("workflow_dispatch").fetch("inputs").fetch("qualification_only")
abort "Expected an opt-in boolean qualification mode" unless input["type"] == "boolean" && input["default"] == false

release = jobs.fetch("release")
qualify = jobs.fetch("qualify")
scope = "github.repository == 'knowz-io/knowz-selfhosted'"
abort "Unexpected publication condition" unless release["if"] == "#{scope} && startsWith(github.ref, 'refs/tags/v') && !inputs.qualification_only"
abort "Unexpected qualification condition" unless qualify["if"] == "#{scope} && inputs.qualification_only"
abort "Qualification requires read-only permissions" unless qualify["permissions"] == {"contents" => "read"}

preflight = release.fetch("steps").take_while { |step| !step.fetch("uses", "").start_with?("docker/login-action@") }
abort "Qualification must run exactly the pre-login steps" unless qualify.fetch("steps") == preflight

tag_check = jobs.fetch("verify-tag")
abort "Publication requires verified tag admission" unless release["needs"] == "verify-tag" && tag_check["if"] == release["if"]
abort "Tag admission must be read-only" unless tag_check["permissions"] == {"contents" => "read", "pull-requests" => "read"}
abort "Private qualification must run independently" if qualify.key?("needs")
