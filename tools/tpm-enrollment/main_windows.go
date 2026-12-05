package main

import (
	"crypto/rsa"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"regexp"
	"unsafe"

	"github.com/google/go-attestation/attest"
	"golang.org/x/sys/windows"
)

var (
	dll          = windows.NewLazySystemDLL("ncrypt.dll")
	openProvider = dll.NewProc("NCryptOpenStorageProvider")
	openKey      = dll.NewProc("NCryptOpenKey")
	freeObject   = dll.NewProc("NCryptFreeObject")
	keyName      = regexp.MustCompile(`^SoulLink\.Registration\.[0-9a-f]{32}$`)
)

type input struct {
	Key   string
	AK    string
	State []byte
	Proof attest.EncryptedCredential
}

func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func run() error {
	if len(os.Args) != 2 {
		return errors.New("expected TPM enrollment operation")
	}
	var request input
	if err := json.NewDecoder(io.LimitReader(os.Stdin, 64*1024)).Decode(&request); err != nil {
		return errors.New("invalid TPM enrollment input")
	}
	tpm, err := attest.OpenTPM(nil)
	if err != nil {
		return fmt.Errorf("open TPM: %w", err)
	}
	defer tpm.Close()
	keys, err := tpm.EKs()
	if err != nil {
		return fmt.Errorf("read device endorsement key: %w", err)
	}
	var ek *attest.EK
	for i := range keys {
		if key, ok := keys[i].Public.(*rsa.PublicKey); ok && key.N.BitLen() >= 2048 && keys[i].Certificate != nil {
			ek = &keys[i]
			break
		}
	}
	if ek == nil {
		return errors.New("no supported TPM endorsement certificate")
	}
	out := json.NewEncoder(os.Stdout)
	switch os.Args[1] {
	case "prepare":
		if !keyName.MatchString(request.Key) || !keyName.MatchString(request.AK) || request.Key == request.AK {
			return errors.New("invalid TPM key names")
		}
		key, err := openNamedKey(request.Key)
		if err != nil {
			return err
		}
		defer freeObject.Call(key)
		ak, err := tpm.NewAK(&attest.AKConfig{Name: request.AK, Algorithm: attest.RSA})
		if err != nil {
			return fmt.Errorf("create TPM attestation key: %w", err)
		}
		defer ak.Close(tpm)
		certification, err := ak.Certify(tpm, key)
		if err != nil {
			return fmt.Errorf("certify registration key: %w", err)
		}
		state, err := ak.Marshal()
		if err != nil {
			return fmt.Errorf("save TPM attestation handle: %w", err)
		}
		return out.Encode(struct {
			EndorsementCertificate []byte                          `json:"endorsementCertificate"`
			Attestation            attest.AttestationParameters    `json:"attestation"`
			RegistrationKey        *attest.CertificationParameters `json:"registrationKey"`
			State                  []byte                          `json:"state"`
		}{ek.Certificate.Raw, ak.AttestationParameters(), certification, state})
	case "activate":
		ak, err := tpm.LoadAK(request.State)
		if err != nil {
			return fmt.Errorf("load TPM attestation handle: %w", err)
		}
		defer ak.Close(tpm)
		proof, err := ak.ActivateCredentialWithEK(tpm, request.Proof, *ek)
		if err != nil {
			return fmt.Errorf("activate TPM challenge: %w", err)
		}
		return out.Encode(struct {
			Proof []byte `json:"proof"`
		}{proof})
	default:
		return errors.New("invalid TPM enrollment operation")
	}
}

func openNamedKey(name string) (uintptr, error) {
	providerName, _ := windows.UTF16PtrFromString("Microsoft Platform Crypto Provider")
	keyName, _ := windows.UTF16PtrFromString(name)
	var provider, key uintptr
	if status, _, _ := openProvider.Call(uintptr(unsafe.Pointer(&provider)),
		uintptr(unsafe.Pointer(providerName)), 0); status != 0 {
		return 0, fmt.Errorf("open TPM storage provider: 0x%x", status)
	}
	defer freeObject.Call(provider)
	if status, _, _ := openKey.Call(provider, uintptr(unsafe.Pointer(&key)),
		uintptr(unsafe.Pointer(keyName)), 0, 0); status != 0 {
		return 0, fmt.Errorf("open TPM registration key: 0x%x", status)
	}
	return key, nil
}
