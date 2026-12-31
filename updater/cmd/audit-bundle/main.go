package main

import (
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"os"

	"chezhi.local/windowsupdater/velopackbundle"
)

func digest(r io.Reader) ([32]byte, error) {
	h := sha256.New()
	_, err := io.Copy(h, r)
	var sum [32]byte
	copy(sum[:], h.Sum(nil))
	return sum, err
}

func verify(setupPath, packagePath, version, product string) error {
	setup, err := os.Open(setupPath)
	if err != nil {
		return err
	}
	defer setup.Close()

	image, err := setup.Stat()
	if err != nil {
		return err
	}
	payload, err := velopackbundle.Payload(setup, image.Size())
	if err != nil {
		return err
	}
	want := velopackbundle.Identity{
		ID: product, Version: version, MainExe: "CheZhi-LicensedCandidate.exe",
	}
	if err := velopackbundle.ValidateArchive(payload, payload.Size(), want); err != nil {
		return err
	}
	full, err := os.Open(packagePath)
	if err != nil {
		return err
	}
	defer full.Close()
	expected, err := digest(full)
	if err != nil {
		return err
	}
	actual, err := digest(payload)
	if err != nil {
		return err
	}
	if actual != expected {
		return errors.New("Setup payload does not match the standalone full package")
	}
	return nil
}

func verifyFullPackage(packagePath, version string) error {
	full, err := os.Open(packagePath)
	if err != nil {
		return err
	}
	defer full.Close()
	info, err := full.Stat()
	if err != nil {
		return err
	}
	return velopackbundle.ValidateArchive(full, info.Size(), velopackbundle.Identity{
		ID: "CheZhiCampus", Version: version, MainExe: "CheZhi-LicensedCandidate.exe",
	})
}

func main() {
	if len(os.Args) == 4 && os.Args[1] == "--full-package" {
		if err := verifyFullPackage(os.Args[2], os.Args[3]); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		return
	}
	args := os.Args[1:]
	product := "CheZhiCampus"
	if len(args) == 4 && args[0] == "--public-first-install" {
		product, args = "CheZhiCampusPublic", args[1:]
	}
	if len(args) != 3 {
		fmt.Fprintln(os.Stderr, "usage: audit-bundle [--public-first-install] SETUP FULL_PACKAGE VERSION")
		os.Exit(2)
	}
	if err := verify(args[0], args[1], args[2], product); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	fmt.Println("VERIFIED_SETUP_FULL_PACKAGE_MATCH")
}
